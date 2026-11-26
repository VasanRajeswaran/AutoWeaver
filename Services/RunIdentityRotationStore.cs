using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record RunIdentitySelection(VpnProfile Vpn, UserAgentProfile UserAgent, string EffectiveUserAgent, int VpnCount, int UserAgentCount);

/// <summary>
/// Atomically reserves the next browser identity across studio/worker processes. A reservation is
/// consumed before connection starts, so a failed attempt does not repeatedly choose the same server.
/// Configuration keys, returned API values and browser credentials are never read or persisted here.
/// </summary>
public sealed class RunIdentityRotationStore
{
    private sealed record Candidate<T>(string Id, string Identity, T Profile, string Effective = "");
    private sealed record State(int Version, string LastVpnId, string LastVpnIdentity, string LastUserAgentId, string LastUserAgentIdentity);
    private readonly string _path;
    private static readonly Regex Endpoint = new(@"^(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.-]+):([0-9]{1,5})$", RegexOptions.CultureInvariant);
    private static readonly Regex AgentId = new(@"^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex Digest = new(@"^[A-F0-9]{64}$", RegexOptions.CultureInvariant);

    public RunIdentityRotationStore(string? path = null)
    {
        if (path != null && string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Provide a rotation history file path.", nameof(path));
        _path = Path.GetFullPath(path ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "run-identity-rotation.json"));
    }

    public RunIdentitySelection Reserve(IReadOnlyList<VpnProfile> vpnProfiles, BrowserSettings settings, string runtimeDefaultUserAgent, CancellationToken token = default, bool randomize = false, bool nativeIdentity = false)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(vpnProfiles);
        ArgumentNullException.ThrowIfNull(settings);
        BrowserSettingsStore.Validate(settings);
        BrowserSettingsStore.ValidateUserAgent(runtimeDefaultUserAgent);
        if (!nativeIdentity && string.IsNullOrWhiteSpace(runtimeDefaultUserAgent)) throw new InvalidDataException("The runtime user agent is unavailable. Initialize the browser before rotating identities.");
        if (vpnProfiles.Count == 0) throw new InvalidDataException("Import at least one browser VPN configuration before running with automatic rotation.");
        if (vpnProfiles.Count > 10000) throw new InvalidDataException("The VPN rotation pool is too large.");

        var vpnIds = new HashSet<string>(StringComparer.Ordinal);
        var vpns = new List<Candidate<VpnProfile>>();
        foreach (var profile in vpnProfiles)
        {
            token.ThrowIfCancellationRequested();
            if (profile == null) throw new InvalidDataException("The VPN rotation pool contains a missing profile.");
            VpnProfileStore.ValidateId(profile.Id); VpnProfileStore.ValidateName(profile.Name);
            if (!vpnIds.Add(profile.Id)) throw new InvalidDataException("The VPN rotation pool contains duplicate profile IDs.");
            var endpoint = profile.Endpoint ?? "";
            var match = Endpoint.Match(endpoint);
            if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535
                || Uri.CheckHostName(match.Groups[1].Value.Trim('[', ']')) == UriHostNameType.Unknown)
                throw new InvalidDataException("A VPN rotation profile has an invalid server endpoint. Reimport its configuration.");
            var endpointKey = match.Groups[1].Value.ToLowerInvariant() + ":" + port.ToString(CultureInfo.InvariantCulture);
            var copy = new VpnProfile { Id = profile.Id, Name = profile.Name, Endpoint = endpoint, RoutesIpv6 = profile.RoutesIpv6 };
            vpns.Add(new(profile.Id, Hash(endpointKey), copy));
        }
        var vpnPool = vpns.OrderBy(p => p.Id, StringComparer.Ordinal).DistinctBy(p => p.Identity, StringComparer.Ordinal).ToArray();
        var agents = settings.Profiles.Select(profile =>
        {
            var resolved = nativeIdentity ? profile.UserAgent : UserAgentVersions.Resolve(profile, runtimeDefaultUserAgent);
            var effective = resolved.Length == 0 ? runtimeDefaultUserAgent : resolved;
            var copy = new UserAgentProfile { Id = profile.Id, Name = profile.Name, UserAgent = resolved, AutoUpdateVersion = profile.AutoUpdateVersion };
            return new Candidate<UserAgentProfile>(profile.Id, Hash(effective), copy, effective);
        }).OrderBy(p => p.Id, StringComparer.Ordinal).DistinctBy(p => p.Identity, StringComparer.Ordinal).ToArray();
        if (nativeIdentity)
            agents = [new(BrowserSettingsStore.DefaultProfileId, Hash("native-browser-identity"),
                new UserAgentProfile { Id = BrowserSettingsStore.DefaultProfileId, Name = "Native browser identity", UserAgent = "" }, "")];

        using var lease = AcquireLock(token);
        var state = Load();
        token.ThrowIfCancellationRequested();
        var vpn = randomize ? Random(vpnPool, state?.LastVpnIdentity) : Next(vpnPool, state?.LastVpnId, state?.LastVpnIdentity);
        var agent = randomize ? Random(agents, state?.LastUserAgentIdentity) : Next(agents, state?.LastUserAgentId, state?.LastUserAgentIdentity);
        Save(new(1, vpn.Id, vpn.Identity, agent.Id, agent.Identity), token);
        return new(vpn.Profile, agent.Profile, agent.Effective, vpnPool.Length, agents.Length);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static Candidate<T> Random<T>(Candidate<T>[] pool, string? previous)
    {
        var eligible = pool.Where(p => p.Identity != previous).ToArray();
        if (eligible.Length == 0) eligible = pool;
        return eligible[RandomNumberGenerator.GetInt32(eligible.Length)];
    }

    private static Candidate<T> Next<T>(Candidate<T>[] pool, string? lastId, string? lastIdentity)
    {
        if (pool.Length == 0) throw new InvalidDataException("The rotation pool is empty.");
        if (lastIdentity == null) return pool[0];
        var current = Array.FindIndex(pool, item => item.Identity == lastIdentity);
        if (current >= 0) return pool[(current + 1) % pool.Length];
        // If the previous profile was deleted, continue beyond its old stable ID rather than
        // shifting an integer cursor into whichever item happens to occupy that array position.
        return pool.FirstOrDefault(item => string.CompareOrdinal(item.Id, lastId) > 0) ?? pool[0];
    }

    private FileStream AcquireLock(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
            }
        }
    }

    private State? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            using var file = File.OpenRead(_path);
            if (file.Length is < 1 or > 8192) throw new InvalidDataException();
            using var doc = JsonDocument.Parse(file, new() { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var expected = new HashSet<string>(["Version", "LastVpnId", "LastVpnIdentity", "LastUserAgentId", "LastUserAgentIdentity"], StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject()) if (!expected.Remove(property.Name)) throw new InvalidDataException();
            if (expected.Count != 0) throw new InvalidDataException();
            var state = new State(root.GetProperty("Version").GetInt32(), root.GetProperty("LastVpnId").GetString()!, root.GetProperty("LastVpnIdentity").GetString()!,
                root.GetProperty("LastUserAgentId").GetString()!, root.GetProperty("LastUserAgentIdentity").GetString()!);
            if (state.Version != 1 || state.LastVpnId == null || state.LastVpnIdentity == null || state.LastUserAgentId == null || state.LastUserAgentIdentity == null
                || !AgentId.IsMatch(state.LastUserAgentId) || !Digest.IsMatch(state.LastVpnIdentity) || !Digest.IsMatch(state.LastUserAgentIdentity)) throw new InvalidDataException();
            VpnProfileStore.ValidateId(state.LastVpnId);
            return state;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or FormatException or KeyNotFoundException)
        { throw new InvalidDataException("Run identity rotation history is invalid. It has been preserved; repair or reset that file before running again."); }
    }

    private void Save(State state, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, new JsonSerializerOptions { WriteIndented = true });
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            token.ThrowIfCancellationRequested();
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
