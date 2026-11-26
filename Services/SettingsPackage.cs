using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>What a settings package can carry. Each kind can be left out at export.</summary>
public enum SettingsKind { UserAgents, VpnConfigurations, Proxies, Connections }
public enum ImportStatus { New, Identical, Conflict }
/// <summary>What happens to an imported item whose name is already used by a different item here.</summary>
public enum ConflictChoice { KeepBoth, Replace }
public enum SettingsPackageError { NotAPackage, NewerVersion, WrongPasswordOrChanged, InvalidContent, ExportFailed, ImportFailed }

public sealed class SettingsPackageException(SettingsPackageError error, string message) : Exception(message)
{
    public SettingsPackageError Error { get; } = error;
}

public sealed class PackageUserAgent
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public bool? AutoUpdateVersion { get; set; }
}

public sealed class PackageVpnConfiguration
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"nordvpn" or "wireguard"; informational only (import works it out again from the configuration).</summary>
    public string Provider { get; set; } = "wireguard";
    /// <summary>The WireGuard configuration text, private key included (the package is encrypted).</summary>
    public string Configuration { get; set; } = "";
}

public sealed class PackageNetworkProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    /// <summary>The proxy password in plain text inside the encrypted package; null when none is saved.</summary>
    public string? Password { get; set; }
    /// <summary>wireguard connections: the <see cref="PackageVpnConfiguration.Id"/> they use.</summary>
    public string VpnConfigurationId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The decrypted contents of a settings package.</summary>
public sealed class SettingsPackageContents
{
    public List<PackageUserAgent> UserAgents { get; set; } = new();
    public List<PackageVpnConfiguration> VpnConfigurations { get; set; } = new();
    public List<PackageNetworkProfile> NetworkProfiles { get; set; } = new();
}

public sealed record SettingsCounts(int UserAgents, int NordVpn, int WireGuard, int Proxies, int Connections)
{
    public int Total => UserAgents + NordVpn + WireGuard + Proxies + Connections;
    public static string Plural(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
    /// <summary>"12 user agents, 48 NordVPN configurations, 3 WireGuard configurations, 2 proxies".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (UserAgents > 0) parts.Add(Plural(UserAgents, "user agent", "user agents"));
        if (NordVpn > 0) parts.Add(Plural(NordVpn, "NordVPN configuration", "NordVPN configurations"));
        if (WireGuard > 0) parts.Add(Plural(WireGuard, "WireGuard configuration", "WireGuard configurations"));
        if (Proxies > 0) parts.Add(Plural(Proxies, "proxy", "proxies"));
        if (Connections > 0) parts.Add(Plural(Connections, "other network connection", "other network connections"));
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }
}

/// <summary>The stores on this computer that a package is exported from or imported into.</summary>
public sealed class SettingsTargets(BrowserSettingsStore browserStore, BrowserSettings browser, VpnProfileStore vpn, NetworkProfileStore network)
{
    public BrowserSettingsStore BrowserStore { get; } = browserStore;
    /// <summary>The saved browser settings (not unsaved edits): imported user agents are added to these.</summary>
    public BrowserSettings Browser { get; } = browser;
    public VpnProfileStore Vpn { get; } = vpn;
    public NetworkProfileStore Network { get; } = network;
}

public sealed record ImportItem(SettingsKind Kind, ImportStatus Status, bool Replaced = false, bool Renamed = false);

/// <summary>What an import would do, before anything changes.</summary>
public sealed class ImportPlan(SettingsPackageContents contents, IReadOnlyList<ImportItem> items, SettingsCounts counts)
{
    public SettingsPackageContents Contents { get; } = contents;
    public IReadOnlyList<ImportItem> Items { get; } = items;
    /// <summary>What the package holds.</summary>
    public SettingsCounts Counts { get; } = counts;
    public int Count(ImportStatus status) => Items.Count(i => i.Status == status);
    public int Count(SettingsKind kind, ImportStatus status) => Items.Count(i => i.Kind == kind && i.Status == status);

    /// <summary>One line per kind: new, identical (skipped) and conflicting counts. Counts only, never names.</summary>
    public string Summary()
    {
        var lines = new List<string>();
        foreach (var (kind, label) in new[] { (SettingsKind.UserAgents, "User agents"), (SettingsKind.VpnConfigurations, "VPN configurations"), (SettingsKind.Proxies, "Proxies"), (SettingsKind.Connections, "Other network connections") })
        {
            if (!Items.Any(i => i.Kind == kind)) continue;
            lines.Add($"{label}: {Count(kind, ImportStatus.New):N0} new, {Count(kind, ImportStatus.Identical):N0} already here (skipped), {Count(kind, ImportStatus.Conflict):N0} with the same name but different settings.");
        }
        return string.Join("\n", lines);
    }
}

public sealed record ImportResult(int Added, int Replaced, int KeptBoth, int Skipped, int ReplaceRefused, BrowserSettings? Browser)
{
    public string Describe() =>
        $"{Added:N0} added, {Replaced:N0} replaced, {KeptBoth:N0} kept both under a new name, {Skipped:N0} already here and skipped."
        + (ReplaceRefused > 0 ? $" {SettingsCounts.Plural(ReplaceRefused, "VPN configuration in use was", "VPN configurations in use were")} kept as both instead of replaced." : "");
}

/// <summary>
/// 0.20.6: settings packages (<c>.awsettings</c>) carry every user agent, VPN configuration (NordVPN and other WireGuard
/// providers), proxy and network connection between computers, for example from a PC to a remote server.
/// <para>File layout: the 8-byte magic <c>AWSETPKG</c>, a 4-byte little-endian header length, the header (UTF-8 JSON:
/// format, version, createdWith, createdAt, the KDF and cipher with their parameters), the ciphertext, and the 16-byte
/// AES-256-GCM tag. The key comes from the user's password with PBKDF2-SHA256 (random 16-byte salt, 600,000 iterations).
/// Everything before the ciphertext is the GCM associated data, so the integrity check covers the header too.</para>
/// <para>Secrets stored with DPAPI are bound to this Windows user, so export decrypts them into memory only and import
/// protects them again for the user on the target computer. Nothing secret is written unencrypted, temporary files
/// included. Import never changes the active connection, the default connection or run settings, and never connects.</para>
/// </summary>
public static class SettingsPackage
{
    public const string Format = "AutoWeaver.SettingsPackage";
    public const int CurrentVersion = 1;
    public const int Iterations = 600_000;
    private const int MaximumIterations = 10_000_000, MaximumHeaderBytes = 4096, TagBytes = 16, NonceBytes = 12, SaltBytes = 16;
    public const long MaximumFileBytes = 64L * 1024 * 1024;
    public const int MinimumPasswordLength = 8;
    public const string Extension = ".awsettings";
    public const string FileFilter = "AutoWeaver settings package (*.awsettings)|*.awsettings";
    private static readonly byte[] Magic = "AWSETPKG"u8.ToArray();
    private const int Prefix = 12; // magic + header length
    private static readonly JsonSerializerOptions PayloadJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 16 };
    private static readonly Regex UserAgentId = new(@"^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex VpnId = new("^[a-f0-9]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex NetworkId = new(@"^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant);

    private sealed class Header
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("createdWith")] public string CreatedWith { get; set; } = "";
        [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; }
        [JsonPropertyName("kdf")] public string Kdf { get; set; } = "";
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("salt")] public byte[]? Salt { get; set; }
        [JsonPropertyName("cipher")] public string Cipher { get; set; } = "";
        [JsonPropertyName("nonce")] public byte[]? Nonce { get; set; }
    }

    public static string CreatedWith
    {
        get
        {
            var assembly = typeof(SettingsPackage).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
                ?? assembly.GetName().Version?.ToString() ?? "";
            return ("AutoWeaver " + version).Trim();
        }
    }

    // ---------------------------------------------------------------- export

    /// <summary>
    /// Everything saved on this computer, with secrets decrypted into memory. Fails (exporting nothing) when a saved VPN
    /// configuration or proxy password cannot be decrypted, rather than leaving it out silently.
    /// </summary>
    public static SettingsPackageContents Collect(SettingsTargets targets)
    {
        var contents = new SettingsPackageContents();
        foreach (var p in targets.Browser.Profiles)
            contents.UserAgents.Add(new PackageUserAgent { Id = p.Id, Name = p.Name, UserAgent = p.UserAgent, AutoUpdateVersion = p.AutoUpdateVersion });
        var failed = 0;
        var vpnProfiles = targets.Vpn.LoadAll();
        failed += targets.Vpn.Warnings.Count;
        foreach (var v in vpnProfiles)
        {
            try
            {
                var config = targets.Vpn.ReadConfiguration(v);
                contents.VpnConfigurations.Add(new PackageVpnConfiguration { Id = v.Id, Name = v.Name, Provider = Provider(config), Configuration = config.CanonicalText });
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or IOException or JsonException or UnauthorizedAccessException) { failed++; }
        }
        if (failed > 0)
            throw new SettingsPackageException(SettingsPackageError.ExportFailed, $"{SettingsCounts.Plural(failed, "saved VPN configuration", "saved VPN configurations")} could not be read on this computer. Import {(failed == 1 ? "it" : "them")} again from the .conf file, then export. Nothing was exported.");
        NetworkSettings network;
        try { network = targets.Network.Load(); }
        catch (InvalidDataException ex) { throw new SettingsPackageException(SettingsPackageError.ExportFailed, ex.Message + " Nothing was exported."); }
        var unreadable = 0;
        foreach (var p in network.Profiles)
        {
            string? password = null;
            if (p.IsProxy && targets.Network.HasPassword(p))
            {
                try { password = targets.Network.Password(p); }
                catch (InvalidOperationException) { unreadable++; continue; }
            }
            contents.NetworkProfiles.Add(new PackageNetworkProfile
            {
                Id = p.Id, Name = p.Name, Type = p.Type, Host = p.Host, Port = p.Port, Username = p.Username, Password = password,
                VpnConfigurationId = p.Type == "wireguard" ? p.VpnProfileId : "", CreatedAt = p.CreatedAt,
            });
        }
        if (unreadable > 0)
            throw new SettingsPackageException(SettingsPackageError.ExportFailed, $"The password of {SettingsCounts.Plural(unreadable, "proxy", "proxies")} could not be decrypted for this Windows user. Set it again in the proxy settings, then export. Nothing was exported.");
        return contents;
    }

    /// <summary>
    /// Only the chosen kinds. A WireGuard connection needs its configuration: it is left out when VPN configurations are,
    /// or when its configuration is missing on this computer.
    /// </summary>
    public static SettingsPackageContents Filter(SettingsPackageContents all, IReadOnlySet<SettingsKind> kinds)
    {
        var result = new SettingsPackageContents();
        if (kinds.Contains(SettingsKind.UserAgents)) result.UserAgents.AddRange(all.UserAgents);
        if (kinds.Contains(SettingsKind.VpnConfigurations)) result.VpnConfigurations.AddRange(all.VpnConfigurations);
        var vpnIds = result.VpnConfigurations.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var p in all.NetworkProfiles)
        {
            if (!kinds.Contains(IsProxy(p.Type) ? SettingsKind.Proxies : SettingsKind.Connections)) continue;
            if (p.Type == "wireguard" && !vpnIds.Contains(p.VpnConfigurationId)) continue;
            result.NetworkProfiles.Add(p);
        }
        return result;
    }

    public static SettingsCounts Count(SettingsPackageContents contents)
    {
        var nord = 0; var other = 0;
        foreach (var v in contents.VpnConfigurations)
        {
            string provider;
            try { provider = Provider(WireGuardConfiguration.Parse(v.Configuration ?? "")); } catch (InvalidDataException) { provider = "wireguard"; }
            if (provider == "nordvpn") nord++; else other++;
        }
        return new(contents.UserAgents.Count, nord, other, contents.NetworkProfiles.Count(p => IsProxy(p.Type)), contents.NetworkProfiles.Count(p => !IsProxy(p.Type)));
    }

    /// <summary>NordVPN configurations use a nordvpn.com server name or NordVPN's DNS servers; anything else counts as another WireGuard provider.</summary>
    public static string Provider(WireGuardConfiguration config)
    {
        var colon = config.Endpoint.LastIndexOf(':');
        var host = (colon > 0 ? config.Endpoint[..colon] : config.Endpoint).Trim('[', ']');
        if (host.EndsWith(".nordvpn.com", StringComparison.OrdinalIgnoreCase)) return "nordvpn";
        foreach (var line in config.CanonicalText.Split('\n'))
            if (line.StartsWith("DNS =", StringComparison.OrdinalIgnoreCase) && (line.Contains("103.86.96.100") || line.Contains("103.86.99.100"))) return "nordvpn";
        return "wireguard";
    }

    public static void ValidateNewPassword(string password, string repeated)
    {
        if (password.Length < MinimumPasswordLength) throw new InvalidDataException($"Choose a password of at least {MinimumPasswordLength} characters.");
        if (password != repeated) throw new InvalidDataException("The two passwords are different. Type the same password twice.");
    }

    /// <summary>The encrypted package bytes. The plaintext exists only in memory and is cleared afterwards.</summary>
    public static byte[] Seal(SettingsPackageContents contents, string password)
    {
        if (password.Length < MinimumPasswordLength) throw new InvalidDataException($"Choose a password of at least {MinimumPasswordLength} characters.");
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var header = JsonSerializer.SerializeToUtf8Bytes(new Header
        {
            Format = Format, Version = CurrentVersion, CreatedWith = CreatedWith, CreatedAt = DateTimeOffset.UtcNow,
            Kdf = "PBKDF2-SHA256", Iterations = Iterations, Salt = salt, Cipher = "AES-256-GCM", Nonce = nonce,
        });
        var plain = JsonSerializer.SerializeToUtf8Bytes(contents, PayloadJson);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var output = new byte[Prefix + header.Length + plain.Length + TagBytes];
            Magic.CopyTo(output, 0);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8, 4), header.Length);
            header.CopyTo(output, Prefix);
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plain, output.AsSpan(Prefix + header.Length, plain.Length), output.AsSpan(output.Length - TagBytes), output.AsSpan(0, Prefix + header.Length));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Writes the (already encrypted) package next to its destination first, then moves it into place.</summary>
    public static void WriteFile(string path, byte[] package)
    {
        var full = Path.GetFullPath(path);
        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(package); output.Flush(flushToDisk: true); }
            File.Move(temporary, full, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // ---------------------------------------------------------------- import

    public static byte[] ReadFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new SettingsPackageException(SettingsPackageError.NotAPackage, "The settings package file was not found.");
        if (info.Length > MaximumFileBytes) throw new SettingsPackageException(SettingsPackageError.NotAPackage, "This file is too large to be an AutoWeaver settings package.");
        return File.ReadAllBytes(path);
    }

    /// <summary>Decrypts and checks a package. A wrong password, a changed file or a newer version changes nothing.</summary>
    public static SettingsPackageContents Open(byte[] file, string password)
    {
        const string notPackage = "This file is not an AutoWeaver settings package.";
        if (file.Length < Prefix + 2 + TagBytes || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new SettingsPackageException(SettingsPackageError.NotAPackage, notPackage);
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(8, 4));
        if (headerLength < 2 || headerLength > MaximumHeaderBytes || Prefix + headerLength + TagBytes > file.Length)
            throw new SettingsPackageException(SettingsPackageError.NotAPackage, notPackage);
        Header? header;
        try { header = JsonSerializer.Deserialize<Header>(file.AsSpan(Prefix, headerLength)); }
        catch (JsonException) { throw new SettingsPackageException(SettingsPackageError.NotAPackage, notPackage); }
        if (header == null || header.Format != Format) throw new SettingsPackageException(SettingsPackageError.NotAPackage, notPackage);
        // Checked before decryption so that a newer package gets the right message. (The header is authenticated below;
        // a changed version number can only cause a refusal here, never an import.)
        if (header.Version > CurrentVersion)
            throw new SettingsPackageException(SettingsPackageError.NewerVersion, $"This settings package was made by a newer version of AutoWeaver (package format {header.Version}; this version reads format {CurrentVersion} and older). Update AutoWeaver on this computer, then import it again. Nothing was imported.");
        if (header.Version < 1 || header.Kdf != "PBKDF2-SHA256" || header.Cipher != "AES-256-GCM" || header.Iterations < Iterations || header.Iterations > MaximumIterations
            || header.Salt is not { Length: >= SaltBytes and <= 64 } || header.Nonce is not { Length: NonceBytes })
            throw new SettingsPackageException(SettingsPackageError.InvalidContent, "This settings package is damaged (its header is not valid). Nothing was imported.");
        var cipherLength = file.Length - Prefix - headerLength - TagBytes;
        var plain = new byte[cipherLength];
        var key = Rfc2898DeriveBytes.Pbkdf2(password ?? "", header.Salt, header.Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            try
            {
                using var aes = new AesGcm(key, TagBytes);
                aes.Decrypt(header.Nonce, file.AsSpan(Prefix + headerLength, cipherLength), file.AsSpan(file.Length - TagBytes), plain, file.AsSpan(0, Prefix + headerLength));
            }
            catch (CryptographicException)
            {
                throw new SettingsPackageException(SettingsPackageError.WrongPasswordOrChanged, "The password is not correct, or the file was changed after it was exported. Nothing was imported.");
            }
            SettingsPackageContents? contents;
            try { contents = JsonSerializer.Deserialize<SettingsPackageContents>(plain, PayloadJson); }
            catch (JsonException) { contents = null; }
            if (contents == null) throw new SettingsPackageException(SettingsPackageError.InvalidContent, "This settings package is damaged (its contents cannot be read). Nothing was imported.");
            contents.UserAgents ??= new(); contents.VpnConfigurations ??= new(); contents.NetworkProfiles ??= new();
            if (contents.UserAgents.Any(x => x == null) || contents.VpnConfigurations.Any(x => x == null) || contents.NetworkProfiles.Any(x => x == null))
                throw new SettingsPackageException(SettingsPackageError.InvalidContent, "This settings package contains an empty item. Nothing was imported.");
            return contents;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Validates every item with the stores' own rules and works out what is new, identical or conflicting. Changes nothing.</summary>
    public static ImportPlan Plan(SettingsPackageContents contents, SettingsTargets targets)
    {
        var resolution = Resolve(contents, targets, ConflictChoice.KeepBoth, new HashSet<string>());
        return new ImportPlan(contents, resolution.Items, Count(contents));
    }

    /// <summary>
    /// Applies the package: every file is prepared (validated, secrets protected for this Windows user) before the first
    /// write, then all are written; if any write fails, the files already written are put back. The active connection,
    /// the default connection, the selected user agent and run settings are never changed, and nothing connects.
    /// </summary>
    /// <param name="protectedVpnIds">VPN configurations that must not be replaced (the one connected now): their conflicts keep both.</param>
    /// <param name="beforeEachWrite">Tests: called before each file write with its index (throw to simulate a failure part-way).</param>
    public static ImportResult Apply(SettingsPackageContents contents, SettingsTargets targets, ConflictChoice choice, IReadOnlySet<string>? protectedVpnIds = null, Action<int>? beforeEachWrite = null)
    {
        var r = Resolve(contents, targets, choice, protectedVpnIds ?? new HashSet<string>());
        var writes = new List<(string Path, byte[] Bytes)>();
        try
        {
            foreach (var (profile, password) in r.Passwords)
            {
                var (id, path, bytes) = targets.Network.Secrets.Prepare(password, "Network: " + profile.Name);
                profile.CredentialId = id; writes.Add((path, bytes));
            }
            foreach (var (profile, config) in r.Vpn) writes.Add(targets.Vpn.PrepareStored(profile, config));
            if (r.Network != null) writes.Add((targets.Network.FilePath, targets.Network.Serialize(r.Network)));
            if (r.Browser != null) writes.Add((targets.BrowserStore.FilePath, BrowserSettingsStore.Serialize(r.Browser)));
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            throw new SettingsPackageException(SettingsPackageError.ImportFailed, "Nothing was imported: " + ex.Message);
        }
        var transaction = new FileTransaction(beforeEachWrite);
        try { foreach (var (path, bytes) in writes) transaction.Write(path, bytes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            var restored = transaction.Rollback();
            throw new SettingsPackageException(SettingsPackageError.ImportFailed, restored
                ? "Nothing was imported: a settings file could not be written. Everything was put back as it was. " + ex.Message
                : "The import failed part-way and some settings files could not be put back. Close AutoWeaver, check the data folder can be written, and import again. " + ex.Message);
        }
        foreach (var old in r.OldCredentials)
        {
            try { targets.Network.Secrets.Delete(old); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        var items = r.Items;
        return new ImportResult(
            Added: items.Count(i => i.Status == ImportStatus.New),
            Replaced: items.Count(i => i.Replaced),
            KeptBoth: items.Count(i => i.Status == ImportStatus.Conflict && !i.Replaced),
            Skipped: items.Count(i => i.Status == ImportStatus.Identical),
            ReplaceRefused: r.ReplaceRefused,
            Browser: r.Browser);
    }

    // ---------------------------------------------------------------- resolution

    private sealed class Resolution
    {
        public readonly List<ImportItem> Items = new();
        public readonly List<(VpnProfile Profile, WireGuardConfiguration Config)> Vpn = new();
        public BrowserSettings? Browser;
        public NetworkSettings? Network;
        public readonly List<(NetworkProfile Profile, string Password)> Passwords = new();
        public readonly List<string> OldCredentials = new();
        public int ReplaceRefused;
    }

    private sealed class Known(string id, string name, string? key, bool added)
    {
        public string Id { get; set; } = id;
        public string Name { get; set; } = name;
        public string? Key { get; set; } = key;
        /// <summary>Added by this import: never a replace target.</summary>
        public bool Added { get; } = added;
    }

    private static bool IsProxy(string? type) => type is "http" or "https" or "socks5";
    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static SettingsPackageException Invalid(string where, string why) =>
        new(SettingsPackageError.InvalidContent, $"{where} is not valid: {why} Nothing was imported.");

    /// <summary>"Name (imported)", then "Name (imported 2)" and so on, within the store's length limit.</summary>
    internal static string UniqueName(string name, IEnumerable<string> taken, int maximum)
    {
        var used = new HashSet<string>(taken.Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? " (imported)" : $" (imported {n})";
            var stem = name.Trim();
            if (stem.Length + suffix.Length > maximum) stem = stem[..Math.Max(1, maximum - suffix.Length)].TrimEnd();
            var candidate = stem + suffix;
            if (!used.Contains(candidate)) return candidate;
        }
    }

    private static Resolution Resolve(SettingsPackageContents c, SettingsTargets t, ConflictChoice choice, IReadOnlySet<string> protectedVpnIds)
    {
        var r = new Resolution();

        // VPN configurations first: WireGuard connections refer to them.
        var vpnKnown = new List<Known>();
        foreach (var v in t.Vpn.LoadAll())
        {
            string? key = null;
            try { key = Hash(t.Vpn.ReadConfiguration(v).CanonicalText); }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or IOException or JsonException or UnauthorizedAccessException) { }
            vpnKnown.Add(new Known(v.Id, v.Name, key, false));
        }
        var vpnIds = vpnKnown.Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        if (Directory.Exists(t.Vpn.DirectoryPath))
            foreach (var file in Directory.EnumerateFiles(t.Vpn.DirectoryPath, "*.json")) vpnIds.Add(Path.GetFileNameWithoutExtension(file)); // never overwrite an unreadable file
        var vpnMap = new Dictionary<string, string>(StringComparer.Ordinal);       // package ID → ID here
        var vpnKeyByPackageId = new Dictionary<string, string>(StringComparer.Ordinal);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < c.VpnConfigurations.Count; i++)
        {
            var item = c.VpnConfigurations[i];
            var where = $"VPN configuration {i + 1} of {c.VpnConfigurations.Count}";
            WireGuardConfiguration config;
            try { VpnProfileStore.ValidateName(item.Name ?? ""); config = WireGuardConfiguration.Parse(item.Configuration ?? ""); }
            catch (InvalidDataException ex) { throw Invalid(where, ex.Message); }
            if (string.IsNullOrEmpty(item.Id) || vpnKeyByPackageId.ContainsKey(item.Id)) throw Invalid(where, "its ID is missing or used twice.");
            var name = item.Name!.Trim(); var key = Hash(config.CanonicalText);
            vpnKeyByPackageId[item.Id] = key;
            var same = vpnKnown.FirstOrDefault(k => k.Key == key);
            if (same != null) { vpnMap[item.Id] = same.Id; r.Items.Add(new(SettingsKind.VpnConfigurations, ImportStatus.Identical)); continue; }
            var named = vpnKnown.FirstOrDefault(k => SameName(k.Name, name));
            string id;
            if (named != null && choice == ConflictChoice.Replace && !named.Added && !replaced.Contains(named.Id) && !protectedVpnIds.Contains(named.Id))
            {
                id = named.Id; name = named.Name; named.Key = key; replaced.Add(id);
                r.Items.Add(new(SettingsKind.VpnConfigurations, ImportStatus.Conflict, Replaced: true));
            }
            else
            {
                if (named != null)
                {
                    if (choice == ConflictChoice.Replace && protectedVpnIds.Contains(named.Id)) r.ReplaceRefused++;
                    name = UniqueName(name, vpnKnown.Select(k => k.Name), 80);
                }
                id = VpnId.IsMatch(item.Id) && !vpnIds.Contains(item.Id) ? item.Id : NewId();
                vpnIds.Add(id); vpnKnown.Add(new Known(id, name, key, true));
                r.Items.Add(new(SettingsKind.VpnConfigurations, named != null ? ImportStatus.Conflict : ImportStatus.New, Renamed: named != null));
            }
            vpnMap[item.Id] = id;
            r.Vpn.Add((new VpnProfile { Id = id, Name = name, Endpoint = config.Endpoint, RoutesIpv6 = config.RoutesIpv6 }, config));
        }

        // User agents: added to the saved settings; the selected profile and every other setting stay as they are.
        if (c.UserAgents.Count > 0)
        {
            var browser = JsonSerializer.Deserialize<BrowserSettings>(JsonSerializer.Serialize(t.Browser))!;
            var ids = browser.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var added = new HashSet<string>(StringComparer.Ordinal);
            var replacedAgents = new HashSet<string>(StringComparer.Ordinal);
            var changed = false;
            for (var i = 0; i < c.UserAgents.Count; i++)
            {
                var item = c.UserAgents[i];
                var where = $"User agent {i + 1} of {c.UserAgents.Count}";
                var candidate = new UserAgentProfile { Name = (item.Name ?? "").Trim(), UserAgent = item.UserAgent ?? "", AutoUpdateVersion = item.AutoUpdateVersion };
                try
                {
                    if (candidate.Name.Length == 0 || candidate.Name.Length > 80 || candidate.Name.Any(char.IsControl)) throw new InvalidDataException("Profile names must contain 1–80 printable characters.");
                    BrowserSettingsStore.ValidateUserAgent(candidate.UserAgent);
                    UserAgentVersions.Validate(candidate);
                }
                catch (InvalidDataException ex) { throw Invalid(where, ex.Message); }
                if (browser.Profiles.Any(p => string.Equals(p.UserAgent, candidate.UserAgent, StringComparison.Ordinal)))
                { r.Items.Add(new(SettingsKind.UserAgents, ImportStatus.Identical)); continue; }
                var named = browser.Profiles.FirstOrDefault(p => SameName(p.Name, candidate.Name));
                if (named != null && choice == ConflictChoice.Replace && !added.Contains(named.Id) && replacedAgents.Add(named.Id))
                {
                    named.UserAgent = candidate.UserAgent; named.AutoUpdateVersion = candidate.AutoUpdateVersion;
                    r.Items.Add(new(SettingsKind.UserAgents, ImportStatus.Conflict, Replaced: true));
                }
                else
                {
                    if (named != null) candidate.Name = UniqueName(candidate.Name, browser.Profiles.Select(p => p.Name), 80);
                    candidate.Id = item.Id != null && UserAgentId.IsMatch(item.Id) && !ids.Contains(item.Id) ? item.Id : NewId();
                    ids.Add(candidate.Id); added.Add(candidate.Id); browser.Profiles.Add(candidate);
                    r.Items.Add(new(SettingsKind.UserAgents, named != null ? ImportStatus.Conflict : ImportStatus.New, Renamed: named != null));
                }
                changed = true;
            }
            if (browser.Profiles.Count > BrowserSettingsStore.MaxProfiles)
                throw new SettingsPackageException(SettingsPackageError.InvalidContent, $"Importing these user agents would go over the limit of {BrowserSettingsStore.MaxProfiles:N0} profiles. Remove some first. Nothing was imported.");
            if (changed) r.Browser = browser;
        }

        // Proxies and other connections. The default connection and Direct Internet permission are not imported.
        if (c.NetworkProfiles.Count > 0)
        {
            NetworkSettings network;
            try { network = t.Network.Load(); }
            catch (InvalidDataException ex) { throw new SettingsPackageException(SettingsPackageError.ImportFailed, ex.Message + " Nothing was imported."); }
            string KeyOf(NetworkProfile p, string? password, string? vpnKey) => p.Type switch
            {
                "direct" => "direct",
                "wireguard" => "wireguard|" + (vpnKey ?? "missing:" + p.VpnProfileId),
                _ => $"{p.Type}|{p.Host.Trim().ToLowerInvariant()}|{p.Port}|{p.Username}|" + (password == null ? "unreadable:" + NewId() : Hash(password)),
            };
            var vpnKeyById = vpnKnown.Where(k => k.Key != null).GroupBy(k => k.Id).ToDictionary(g => g.Key, g => g.First().Key!, StringComparer.Ordinal);
            var known = new List<(NetworkProfile Profile, Known Entry)>();
            foreach (var p in network.Profiles)
            {
                string? password = "";
                if (p.IsProxy && t.Network.HasPassword(p)) { try { password = t.Network.Password(p); } catch (InvalidOperationException) { password = null; } }
                known.Add((p, new Known(p.Id, p.Name, KeyOf(p, password, vpnKeyById.GetValueOrDefault(p.VpnProfileId)), false)));
            }
            var ids = network.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var replacedProfiles = new HashSet<string>(StringComparer.Ordinal);
            var changed = false;
            for (var i = 0; i < c.NetworkProfiles.Count; i++)
            {
                var item = c.NetworkProfiles[i];
                var kind = IsProxy(item.Type) ? SettingsKind.Proxies : SettingsKind.Connections;
                var where = $"{(kind == SettingsKind.Proxies ? "Proxy" : "Network connection")} {i + 1} of {c.NetworkProfiles.Count}";
                var p = new NetworkProfile
                {
                    Name = (item.Name ?? "").Trim(), Type = item.Type ?? "", Host = (item.Host ?? "").Trim(), Port = item.Port, Username = (item.Username ?? "").Trim(),
                    CreatedAt = item.CreatedAt == default ? DateTimeOffset.UtcNow : item.CreatedAt,
                };
                string? vpnKey = null;
                if (p.Type == "wireguard")
                {
                    if (!vpnMap.TryGetValue(item.VpnConfigurationId ?? "", out var target)) throw Invalid(where, "it uses a VPN configuration that is not in the package.");
                    p.VpnProfileId = target; vpnKey = vpnKeyByPackageId[item.VpnConfigurationId!];
                }
                var password = p.IsProxy ? item.Password ?? "" : "";
                try
                {
                    NetworkProfileStore.Validate(p);
                    if (password.Length > 8192 || password.Any(ch => ch is '\r' or '\n' or '\0')) throw new InvalidDataException("The proxy password must be up to 8,192 characters on one line.");
                }
                catch (InvalidDataException ex) { throw Invalid(where, ex.Message); }
                var key = KeyOf(p, password, vpnKey);
                if (known.Any(k => k.Entry.Key == key)) { r.Items.Add(new(kind, ImportStatus.Identical)); continue; }
                var named = known.FirstOrDefault(k => SameName(k.Entry.Name, p.Name));
                if (named.Profile != null && choice == ConflictChoice.Replace && !named.Entry.Added && replacedProfiles.Add(named.Profile.Id))
                {
                    var old = named.Profile;
                    old.Type = p.Type; old.Host = p.Host; old.Port = p.Port; old.Username = p.Username; old.VpnProfileId = p.VpnProfileId;
                    old.LastTestedAt = null; old.LastTestResult = ""; old.LastExitIp = "";
                    if (old.CredentialId.Length > 0) r.OldCredentials.Add(old.CredentialId);
                    old.CredentialId = "";
                    if (password.Length > 0) r.Passwords.Add((old, password));
                    named.Entry.Key = key;
                    r.Items.Add(new(kind, ImportStatus.Conflict, Replaced: true));
                }
                else
                {
                    if (named.Profile != null) p.Name = UniqueName(p.Name, known.Select(k => k.Entry.Name), 100);
                    p.Id = item.Id != null && NetworkId.IsMatch(item.Id) && !ids.Contains(item.Id) ? item.Id : NewId();
                    ids.Add(p.Id); network.Profiles.Add(p);
                    if (password.Length > 0) r.Passwords.Add((p, password));
                    known.Add((p, new Known(p.Id, p.Name, key, true)));
                    r.Items.Add(new(kind, named.Profile != null ? ImportStatus.Conflict : ImportStatus.New, Renamed: named.Profile != null));
                }
                changed = true;
            }
            if (changed) r.Network = network;
        }
        return r;
    }

    /// <summary>Writes several files as one change: each replaced file's previous contents are kept in memory and put back if a later write fails.</summary>
    private sealed class FileTransaction(Action<int>? beforeEachWrite)
    {
        private readonly List<(string Path, byte[]? Original)> _written = new();

        public void Write(string path, byte[] bytes)
        {
            beforeEachWrite?.Invoke(_written.Count);
            var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
            _written.Add((path, original));
            WriteAtomic(path, bytes);
        }

        /// <summary>True when every written file was put back.</summary>
        public bool Rollback()
        {
            var ok = true;
            for (var i = _written.Count - 1; i >= 0; i--)
            {
                var (path, original) = _written[i];
                try { if (original == null) { if (File.Exists(path)) File.Delete(path); } else WriteAtomic(path, original); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ok = false; }
            }
            return ok;
        }

        private static void WriteAtomic(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(flushToDisk: true); }
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
