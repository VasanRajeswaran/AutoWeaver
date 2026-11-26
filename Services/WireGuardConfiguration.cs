using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>A deliberately limited, data-only WireGuard client configuration. No scripts or includes.</summary>
public sealed record WireGuardConfiguration(string CanonicalText, string Endpoint, bool RoutesIpv6)
{
    public const int MaximumBytes = 65536;
    public static WireGuardConfiguration Parse(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw new InvalidDataException("WireGuard configuration exceeds 64 KB.");
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        string section = "";
        foreach (var original in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = original.Split('#', 2)[0].Trim();
            if (line.Length == 0) continue;
            if (line.Any(character => char.IsControl(character) && character != '\t')) throw new InvalidDataException("Configuration contains invalid control characters.");
            if (line.StartsWith('['))
            {
                if (line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase)) section = "Interface";
                else if (line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase)) section = "Peer";
                else throw new InvalidDataException("Only Interface and Peer sections are supported.");
                if (sections.ContainsKey(section)) throw new InvalidDataException("Import a client configuration with one Interface and one Peer.");
                current = new(StringComparer.OrdinalIgnoreCase); sections.Add(section, current); continue;
            }
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (current == null || pair.Length != 2 || pair[1].Length == 0) throw new InvalidDataException("Configuration contains an invalid setting.");
            var allowed = section == "Interface" ? new[] { "PrivateKey", "Address", "DNS", "MTU", "ListenPort" }
                : new[] { "PublicKey", "PresharedKey", "AllowedIPs", "Endpoint", "PersistentKeepalive" };
            var key = allowed.FirstOrDefault(value => value.Equals(pair[0], StringComparison.OrdinalIgnoreCase));
            if (key == null) throw new InvalidDataException("Configuration contains an unsupported directive. Script hooks and external file references are not accepted.");
            if (!current.TryAdd(key, pair[1])) throw new InvalidDataException("Configuration contains a duplicate setting.");
        }
        if (!sections.TryGetValue("Interface", out var local) || !sections.TryGetValue("Peer", out var peer))
            throw new InvalidDataException("Configuration needs one Interface and one Peer.");
        string Required(Dictionary<string, string> settings, string key) => settings.TryGetValue(key, out var value) ? value : throw new InvalidDataException($"Configuration is missing {key}.");
        void Key(string value)
        {
            Span<byte> data = stackalloc byte[32];
            if (!Convert.TryFromBase64String(value, data, out var bytes) || bytes != 32 || data.ToArray().All(b => b == 0))
                throw new InvalidDataException("A WireGuard key has an invalid format.");
        }
        Key(Required(local, "PrivateKey")); Key(Required(peer, "PublicKey"));
        if (peer.TryGetValue("PresharedKey", out var psk)) Key(psk);
        static string[] Tokens(string value) => value.Split(',', StringSplitOptions.TrimEntries);
        static bool Cidr(string token)
        {
            var parts = token.Split('/');
            return parts.Length == 2 && IPAddress.TryParse(parts[0], out var address) && int.TryParse(parts[1], out var prefix)
                && prefix >= 0 && prefix <= (address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
        }
        if (!Tokens(Required(local, "Address")).All(Cidr) || !Tokens(Required(peer, "AllowedIPs")).All(Cidr))
            throw new InvalidDataException("Address and AllowedIPs must contain valid IP/prefix entries.");
        var routes = Tokens(peer["AllowedIPs"]);
        if (!routes.Contains("0.0.0.0/0")) throw new InvalidDataException("This integration requires a full-tunnel VPN configuration with AllowedIPs = 0.0.0.0/0.");
        if (local.TryGetValue("DNS", out var dns) && !Tokens(dns).All(value => IPAddress.TryParse(value, out _)))
            throw new InvalidDataException("DNS must contain IP addresses, not commands or file paths.");
        static void Number(Dictionary<string, string> settings, string key, int min, int max)
        {
            if (settings.TryGetValue(key, out var value) && (!int.TryParse(value, out var number) || number < min || number > max))
                throw new InvalidDataException($"{key} is outside its supported range.");
        }
        Number(local, "MTU", 576, 9000); Number(local, "ListenPort", 0, 65535); Number(peer, "PersistentKeepalive", 0, 65535);
        var endpoint = Required(peer, "Endpoint");
        var match = Regex.Match(endpoint, @"^(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.-]+):([0-9]{1,5})$");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var port) || port < 1 || port > 65535
            || Uri.CheckHostName(match.Groups[1].Value.Trim('[', ']')) == UriHostNameType.Unknown)
            throw new InvalidDataException("Endpoint must be a hostname or IP address with a valid port.");
        var canonical = new StringBuilder();
        foreach (var name in new[] { "Interface", "Peer" })
        {
            canonical.AppendLine($"[{name}]");
            foreach (var pair in sections[name]) canonical.AppendLine($"{pair.Key} = {pair.Value}");
            canonical.AppendLine();
        }
        return new(canonical.ToString(), endpoint, routes.Contains("::/0"));
    }
}
