using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>One proxy AutoWeaver.exe may reach while the network kill switch is on: a literal IP address and one TCP port.</summary>
public sealed record ProxyException(string Address, int Port);

/// <summary>
/// Authenticated proxies under the network kill switch, kept as narrow as Windows Firewall allows.
///
/// Windows Firewall block rules always win over allow rules, so an exception is made by NOT blocking one endpoint:
/// AutoWeaver.exe's outbound block rules (and only AutoWeaver.exe's: it runs the gateway that signs in to the proxy;
/// the browsers keep their full block rules and only ever talk to that gateway on loopback) cover every address except
/// loopback and the proxy IPs, and for each proxy IP two more block rules cover every other TCP port and all UDP. So
/// AutoWeaver.exe can open TCP connections to exactly the configured IP and port, and nothing else.
///
/// Exceptions are chosen by the user per proxy (Browser &amp; VPN › Proxies), stored in the engines folder, applied by the
/// administrator-installed sync task, and capped at four. Only literal IP addresses are accepted (no name is ever looked
/// up for the proxy itself), never loopback, unspecified, multicast or broadcast addresses.
/// </summary>
public static class ProxyFirewallExceptions
{
    public const int Maximum = 4;
    public static string FileFor(string enginesRoot) => Path.Combine(enginesRoot, "firewall-proxy-exceptions.json");

    public static IPAddress? ParseLiteral(string host)
    {
        var text = host.Trim().Trim('[', ']');
        return IPAddress.TryParse(text, out var ip) && (text.Contains(':') || text.Count(c => c == '.') == 3) ? ip : null;
    }

    /// <summary>Why an address cannot be an exception (null when it can).</summary>
    public static string? Refusal(IPAddress ip, int port)
    {
        if (port is < 1 or > 65535) return "the port must be 1–65535";
        if (IPAddress.IsLoopback(ip)) return "a loopback address needs no exception";
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast) || ip.Equals(IPAddress.None)) return "that address is not a single computer";
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && (ip.IsIPv6Multicast || ip.IsIPv4MappedToIPv6)) return "that IPv6 address is not supported";
        if (ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes()[0] >= 224) return "multicast and reserved addresses are not supported";
        return null;
    }

    public static List<ProxyException> Load(string enginesRoot)
    {
        try
        {
            var file = FileFor(enginesRoot);
            if (!File.Exists(file) || new FileInfo(file).Length > 16 * 1024) return [];
            var list = JsonSerializer.Deserialize<List<ProxyException>>(File.ReadAllText(file)) ?? [];
            // Re-validated on every read: the file sits in a folder the user can write, and SYSTEM applies it.
            return list.Where(e => ParseLiteral(e.Address) is { } ip && Refusal(ip, e.Port) == null)
                .Select(e => new ProxyException(ParseLiteral(e.Address)!.ToString(), e.Port)).Distinct().Take(Maximum).ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(string enginesRoot, IEnumerable<ProxyException> exceptions)
    {
        var list = exceptions.Distinct().ToList();
        if (list.Count > Maximum) throw new InvalidOperationException($"At most {Maximum} proxies can be allowed while the kill switch is on.");
        foreach (var e in list)
            if (ParseLiteral(e.Address) is not { } ip || Refusal(ip, e.Port) is { } why) throw new InvalidOperationException($"{e.Address}:{e.Port} cannot be allowed: {(ParseLiteral(e.Address) == null ? "use the proxy's IP address, not a name" : Refusal(ParseLiteral(e.Address)!, e.Port))}.");
        Directory.CreateDirectory(enginesRoot);
        var file = FileFor(enginesRoot); var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list));
        File.Move(temp, file, true);
    }

    // ---------------------------------------------------------------- address and port arithmetic

    private static BigInteger ToNumber(IPAddress ip) => new(ip.GetAddressBytes(), isUnsigned: true, isBigEndian: true);
    private static IPAddress ToAddress(BigInteger n, bool v6)
    {
        var bytes = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        var size = v6 ? 16 : 4;
        var full = new byte[size]; Array.Copy(bytes, 0, full, size - bytes.Length, bytes.Length);
        return new IPAddress(full);
    }

    /// <summary>"a-b,c-d" minus single addresses: the ranges left, in Windows Firewall's notation.</summary>
    public static string Subtract(string ranges, IEnumerable<IPAddress> remove, bool v6)
    {
        var list = ParseRanges(ranges, v6);
        foreach (var ip in remove.Where(a => (a.AddressFamily == AddressFamily.InterNetworkV6) == v6).Select(ToNumber).Distinct())
            list = list.SelectMany(r => ip < r.Start || ip > r.End ? [r] : new[] { (r.Start, ip - 1), (ip + 1, r.End) }.Where(x => x.Item1 <= x.Item2)).ToList();
        return string.Join(",", list.Select(r => r.Start == r.End ? ToAddress(r.Start, v6).ToString() : ToAddress(r.Start, v6) + "-" + ToAddress(r.End, v6)));
    }

    /// <summary>Every TCP port except one, in Windows Firewall's notation ("1-1079,1081-65535").</summary>
    public static string PortComplement(int port) =>
        string.Join(",", new[] { (1, port - 1), (port + 1, 65535) }.Where(r => r.Item1 <= r.Item2).Select(r => r.Item1 == r.Item2 ? r.Item1.ToString() : $"{r.Item1}-{r.Item2}"));

    /// <summary>Parses Windows Firewall address lists: "a-b", single addresses and "a/mask" (only the families asked for).</summary>
    public static List<(BigInteger Start, BigInteger End)> ParseRanges(string text, bool v6)
    {
        var list = new List<(BigInteger, BigInteger)>();
        foreach (var raw in text.Replace(" ", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Equals("*", StringComparison.Ordinal) || raw.Equals("Any", StringComparison.OrdinalIgnoreCase))
            { list.Add((BigInteger.Zero, v6 ? (BigInteger.One << 128) - 1 : (BigInteger.One << 32) - 1)); continue; }
            var part = raw;
            if (part.Contains('/'))
            {
                var pieces = part.Split('/');
                if (!IPAddress.TryParse(pieces[0], out var net) || (net.AddressFamily == AddressFamily.InterNetworkV6) != v6) continue;
                var bits = v6 ? 128 : 32;
                int prefix = IPAddress.TryParse(pieces[1], out var mask) && mask.AddressFamily == AddressFamily.InterNetwork
                    ? mask.GetAddressBytes().Sum(b => BitOperations.PopCount(b)) : int.TryParse(pieces[1], out var p) ? p : bits;
                var size = BigInteger.One << (bits - prefix);
                var start = ToNumber(net) / size * size;
                list.Add((start, start + size - 1)); continue;
            }
            var ends = part.Split('-');
            if (!IPAddress.TryParse(ends[0], out var a) || (a.AddressFamily == AddressFamily.InterNetworkV6) != v6) continue;
            var b = ends.Length > 1 && IPAddress.TryParse(ends[1], out var parsed) ? parsed : a;
            list.Add((ToNumber(a), ToNumber(b)));
        }
        return list;
    }

    private static bool Covered(IEnumerable<(BigInteger Start, BigInteger End)> rules, BigInteger start, BigInteger end)
    {
        var at = start;
        foreach (var r in rules.OrderBy(r => r.Start))
        {
            if (r.Start > at) break;
            if (r.End >= at) at = r.End + 1;
            if (at > end) return true;
        }
        return at > end;
    }

    // ---------------------------------------------------------------- the rules

    public const string V4 = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255";
    public const string V6 = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";

    public sealed record RuleSpec(string Label, string Protocol, string RemoteAddress, string? RemotePort);

    /// <summary>AutoWeaver.exe's outbound block rules for these exceptions (with none: the usual IPv4 + IPv6 pair).</summary>
    public static List<RuleSpec> AppOutboundRules(IReadOnlyCollection<ProxyException> exceptions)
    {
        var ips = exceptions.Select(e => IPAddress.Parse(e.Address)).ToList();
        var rules = new List<RuleSpec>
        {
            new("IPv4", "Any", ips.Any(i => i.AddressFamily == AddressFamily.InterNetwork) ? Subtract(V4, ips, false) : V4, null),
            new("IPv6", "Any", ips.Any(i => i.AddressFamily == AddressFamily.InterNetworkV6) ? Subtract(V6, ips, true) : V6, null),
        };
        foreach (var group in exceptions.GroupBy(e => e.Address))
        {
            // One TCP port per address: several proxies on one IP keep each of their ports open, nothing else.
            var open = group.Select(e => e.Port).Distinct().OrderBy(p => p).ToList();
            var closed = new List<string>(); var from = 1;
            foreach (var p in open) { if (p > from) closed.Add(p - 1 == from ? $"{from}" : $"{from}-{p - 1}"); from = p + 1; }
            if (from <= 65535) closed.Add(from == 65535 ? "65535" : $"{from}-65535");
            rules.Add(new($"proxy {group.Key} other TCP ports", "TCP", group.Key, string.Join(",", closed)));
            rules.Add(new($"proxy {group.Key} UDP", "UDP", group.Key, null));
        }
        return rules;
    }

    /// <summary>A short fingerprint of a rule set, kept in the rules' description so the sync task only rewrites them when they change.</summary>
    public static string Signature(IEnumerable<RuleSpec> rules) =>
        "aw-sig:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", rules.Select(r => $"{r.Protocol};{r.RemoteAddress};{r.RemotePort}")))))[..16];

    public sealed record RuleInfo(int Protocol, string RemoteAddresses, string RemotePorts);

    /// <summary>
    /// Whether a program's enabled outbound block rules cover every non-loopback address except the exceptions, and, for
    /// each exception address that is left open, every TCP port but the allowed ones and all UDP.
    /// </summary>
    public static (bool Ok, string Detail) Covers(IReadOnlyCollection<RuleInfo> rules, IReadOnlyCollection<ProxyException> exceptions)
    {
        var any = rules.Where(r => r.Protocol == 256).ToList();
        var problems = new List<string>();
        foreach (var v6 in new[] { false, true })
        {
            var wanted = ParseRanges(exceptions.Count == 0 ? (v6 ? V6 : V4) : Subtract(v6 ? V6 : V4, exceptions.Select(e => IPAddress.Parse(e.Address)), v6), v6);
            var have = any.SelectMany(r => ParseRanges(r.RemoteAddresses, v6)).ToList();
            if (!wanted.All(w => Covered(have, w.Start, w.End))) problems.Add($"missing {(v6 ? "IPv6" : "IPv4")} block rule");
        }
        foreach (var group in exceptions.GroupBy(e => e.Address))
        {
            var ip = ToNumber(IPAddress.Parse(group.Key)); var v6 = IPAddress.Parse(group.Key).AddressFamily == AddressFamily.InterNetworkV6;
            if (any.Any(r => ParseRanges(r.RemoteAddresses, v6).Any(x => x.Start <= ip && ip <= x.End))) continue;   // still fully blocked: stricter, fine
            bool On(RuleInfo r) => ParseRanges(r.RemoteAddresses, v6).Any(x => x.Start <= ip && ip <= x.End);
            var tcpPorts = rules.Where(r => r.Protocol == 6 && On(r)).SelectMany(r => PortRanges(r.RemotePorts)).ToList();
            var allowed = group.Select(e => e.Port).ToHashSet();
            var blocked = new bool[65536];
            foreach (var (s, e) in tcpPorts) for (var p = Math.Max(1, s); p <= Math.Min(65535, e); p++) blocked[p] = true;
            var closedOk = Enumerable.Range(1, 65535).All(p => blocked[p] || allowed.Contains(p));
            if (!closedOk) problems.Add($"the other TCP ports of {group.Key} are not blocked");
            if (!rules.Any(r => r.Protocol == 17 && On(r) && (r.RemotePorts is "" or "*" or "Any"))) problems.Add($"UDP to {group.Key} is not blocked");
        }
        return problems.Count == 0 ? (true, exceptions.Count == 0 ? "IPv4 and IPv6 block rules present and enabled" : $"block rules present and enabled; open only: {string.Join(", ", exceptions.Select(e => $"TCP {e.Address}:{e.Port}"))}")
            : (false, string.Join("; ", problems));
    }

    private static IEnumerable<(int Start, int End)> PortRanges(string text) =>
        text.Replace(" ", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            if (p is "*" or "Any") return (1, 65535);
            var ends = p.Split('-');
            return int.TryParse(ends[0], out var a) ? (a, ends.Length > 1 && int.TryParse(ends[1], out var b) ? b : a) : (0, -1);
        }).Where(r => r.Item1 <= r.Item2);
}
