using System.Net;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>
/// Turns what was typed in the address bar into a URL, the way browsers do:
/// a full address is used as typed; something that looks like a domain opens over HTTPS; Ctrl+Enter completes a
/// single word to www.word.com; anything else becomes a Google search. localhost and IP addresses (usually local
/// test servers) open over plain HTTP.
/// </summary>
public static partial class AddressInput
{
    public const string SearchUrl = "https://www.google.com/search?q=";

    // host[:port][/path?query#fragment], host = labels joined by dots, ending in a 2+ letter top-level domain.
    [GeneratedRegex(@"^(?<host>(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63})(?::(?<port>\d{1,5}))?(?<rest>[/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DomainPattern();
    [GeneratedRegex(@"^(?<host>localhost|\d{1,3}(?:\.\d{1,3}){3}|\[[0-9a-f:.]+\])(?::(?<port>\d{1,5}))?(?<rest>[/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalPattern();
    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemePattern();
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleLabel();

    private static readonly string[] KnownSchemes = ["http", "https", "file", "about", "edge", "data", "view-source"];

    /// <param name="text">What was typed.</param>
    /// <param name="completeDotCom">Ctrl+Enter: a single word becomes https://www.word.com.</param>
    /// <returns>The URL to open, or null when nothing was typed.</returns>
    public static string? Resolve(string? text, bool completeDotCom = false)
    {
        var input = (text ?? "").Trim();
        if (input.Length == 0) return null;

        // Ctrl+Enter: "google" -> https://www.google.com (a word with an existing domain keeps it).
        if (completeDotCom && !input.Contains(' '))
        {
            var bare = input.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? input[4..] : input;
            if (SingleLabel().IsMatch(bare)) return $"https://www.{bare.ToLowerInvariant()}.com/";
        }

        // Already a full address with a scheme we open (https://…, file:…, about:blank).
        if (SchemePattern().IsMatch(input))
        {
            var scheme = input[..input.IndexOf(':')].ToLowerInvariant();
            if (KnownSchemes.Contains(scheme) && Uri.TryCreate(input, UriKind.Absolute, out var full)) return full.AbsoluteUri;
            // "localhost:3000" or "example.com:8080/x" also start with "word:"; fall through to the host checks.
        }

        if (!input.Contains(' '))
        {
            if (LocalPattern().Match(input) is { Success: true } local && ValidPort(local) && ValidHost(local.Groups["host"].Value))
                return Build("http", input);
            if (DomainPattern().Match(input) is { Success: true } domain && ValidPort(domain))
                return Build("https", input);
        }

        return SearchUrl + Uri.EscapeDataString(input);
    }

    /// <summary>What "Paste and go" / "Paste and search" opens for the clipboard text.</summary>
    public sealed record PasteAction(string Url, bool IsSearch);

    /// <summary>Schemes Paste and go never opens (scripts, local files, embedded data, browser-internal pages).</summary>
    private static readonly string[] RefusedSchemes = ["javascript", "vbscript", "data", "file", "about", "edge", "chrome", "view-source", "blob", "filesystem", "intent", "shell", "res", "jar", "livescript", "mhtml", "ftp"];

    /// <summary>
    /// The address bar's "Paste and go": the clipboard text resolved like typed text (an address, a domain, else a
    /// Google search), but only ever to an http or https address. Text with a refused scheme (javascript:, data:,
    /// file: …), a local file path, control characters or more than 2,048 characters gives null: nothing is offered.
    /// A link wrapped over several lines is joined back together; other multi-line text becomes one search.
    /// </summary>
    public static PasteAction? PasteTarget(string? clipboard)
    {
        var lines = (clipboard ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var text = lines.All(l => !l.Contains(' ') && !l.Contains('\t')) ? string.Concat(lines) : string.Join(" ", lines);
        text = text.Replace('\t', ' ').Trim();
        if (text.Length is 0 or > 2048 || text.Any(char.IsControl)) return null;
        // A local path (C:\…, \\server\share) is never opened from the clipboard.
        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && (text.Length == 2 || text[2] is '\\' or '/')) return null;
        if (SchemePattern().IsMatch(text))
        {
            var scheme = text[..text.IndexOf(':')].ToLowerInvariant();
            if (RefusedSchemes.Contains(scheme) || scheme.StartsWith("ms-", StringComparison.Ordinal)) return null;
        }
        var url = Resolve(text);
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        return new(uri.AbsoluteUri, url.StartsWith(SearchUrl, StringComparison.Ordinal));
    }

    private static bool ValidPort(Match match) => !match.Groups["port"].Success || int.Parse(match.Groups["port"].Value) is > 0 and <= 65535;

    private static bool ValidHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host.Trim('[', ']'), out _);

    private static string Build(string scheme, string input) =>
        Uri.TryCreate($"{scheme}://{input}", UriKind.Absolute, out var uri) ? uri.AbsoluteUri : SearchUrl + Uri.EscapeDataString(input);
}
