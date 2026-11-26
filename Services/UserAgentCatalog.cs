using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>One ready-made user agent. SameEngine is true for Chromium browsers, which match the embedded browser.</summary>
public sealed record CatalogAgent(string Id, string Group, string Name, string UserAgent, bool SameEngine);

/// <summary>
/// Current user agents of the major browsers. Modern browsers freeze most of the string (Chrome's
/// "reduced" user agent reports 10.0 / 10_15_7 / Android 10 for every device), so the realistic set is
/// small: browser × platform × recent versions. Versions follow the embedded Chromium runtime, so the
/// catalog stays current as WebView2 updates instead of ageing into rare, conspicuous strings.
/// </summary>
public static class UserAgentCatalog
{
    private static readonly Regex Major = new(@"\b(?:Chrome|Chromium|Edg)/([0-9]+)\.", RegexOptions.CultureInvariant);

    public static IReadOnlyList<CatalogAgent> Build(string runtimeUserAgent)
    {
        var match = Major.Match(runtimeUserAgent ?? "");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var m) || m < 100)
            throw new InvalidOperationException("The browser runtime version is unavailable; open a page first.");
        var list = new List<CatalogAgent>();
        void Add(string id, string group, string name, string userAgent, bool sameEngine = true) => list.Add(new(id, group, name, userAgent, sameEngine));
        const string webkit = "AppleWebKit/537.36 (KHTML, like Gecko)";
        static string V(int major) => $"{major}.0.0.0";
        var desktops = new (string Key, string Name, string Platform)[]
        {
            ("win", "Windows", "Windows NT 10.0; Win64; x64"),
            ("mac", "macOS", "Macintosh; Intel Mac OS X 10_15_7"),
            ("linux", "Linux", "X11; Linux x86_64"),
        };

        foreach (var (key, name, platform) in desktops)
        {
            Add($"cat-chrome-{key}-{m}", "Chrome", $"Chrome {m} · {name}", $"Mozilla/5.0 ({platform}) {webkit} Chrome/{V(m)} Safari/537.36");
            Add($"cat-edge-{key}-{m}", "Edge", $"Edge {m} · {name}", $"Mozilla/5.0 ({platform}) {webkit} Chrome/{V(m)} Safari/537.36 Edg/{V(m)}");
        }
        return list;
    }
}
