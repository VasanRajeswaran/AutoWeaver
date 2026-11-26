using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>What a piece of a run-log line is, for colouring it like a code editor.</summary>
public enum LogTokenKind { Text, Time, Category, Separator, String, Number, Name, Url, Step, Good, Bad, Warn }

/// <summary>
/// Splits one run-log line into coloured pieces. Pure and cheap (one regular expression per line), so it can run for
/// every line without slowing replay. The pieces always join back into exactly the original line.
/// </summary>
public static partial class LogHighlighter
{
    [GeneratedRegex(@"(?<url>https?://[^\s'""‘’]+)|(?<str>'[^'\n]*'|‘[^’\n]*’|""[^""\n]*"")|(?<step>\b(?:[Ss]tep|[Rr]un|[Aa]ttempt|[Rr]epetition)\s+\d+(?:\s*(?:/|of)\s*\d+)?\b)|(?<ip>\b\d{1,3}(?:\.\d{1,3}){3}\b)|(?<name>\b[a-z]{2,3}\d{2,}\b)|(?<num>\b\d+(?:[.,]\d+)?(?:\s?(?:ms|s|min|h|MB|KB|px|%))?\b)|(?<bad>\b(?:failed|failure|errors?|could not|cannot|can't|blocked|timed out|did not|not protecting|unavailable|invalid|stopped|rejected|exception)\b)|(?<good>\b(?:verified|completed|passed|succeeded|saved|connected|ready|restored|deleted|cleared|moved)\b)|(?<warn>\b(?:warning|retrying|retry|retries|trying|skipped|paused|waiting|interrupted)\b)|(?<sep>·)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    [GeneratedRegex(@"^(?<time>\d{2}:\d{2}:\d{2})(?<gap>\s+)")]
    private static partial Regex Time();

    public static IReadOnlyList<(string Text, LogTokenKind Kind)> Split(string line)
    {
        var parts = new List<(string, LogTokenKind)>();
        var rest = line;
        if (Time().Match(line) is { Success: true } time)
        {
            parts.Add((time.Groups["time"].Value, LogTokenKind.Time));
            parts.Add((time.Groups["gap"].Value, LogTokenKind.Text));
            rest = line[time.Length..];
        }
        // "Browser VPN · connecting …": a short leading label before the first separator reads as the line's category.
        var dot = rest.IndexOf(" · ", StringComparison.Ordinal);
        if (dot is > 0 and <= 32 && !rest[..dot].Any(char.IsDigit))
        {
            parts.Add((rest[..dot], LogTokenKind.Category));
            parts.Add((" · ", LogTokenKind.Separator));
            rest = rest[(dot + 3)..];
        }
        var at = 0;
        foreach (Match match in Tokens().Matches(rest))
        {
            if (match.Index > at) parts.Add((rest[at..match.Index], LogTokenKind.Text));
            var kind = match.Groups["url"].Success ? LogTokenKind.Url : match.Groups["str"].Success ? LogTokenKind.String
                : match.Groups["step"].Success ? LogTokenKind.Step : match.Groups["ip"].Success || match.Groups["num"].Success ? LogTokenKind.Number
                : match.Groups["name"].Success ? LogTokenKind.Name : match.Groups["bad"].Success ? LogTokenKind.Bad
                : match.Groups["good"].Success ? LogTokenKind.Good : match.Groups["warn"].Success ? LogTokenKind.Warn : LogTokenKind.Separator;
            parts.Add((match.Value, kind));
            at = match.Index + match.Length;
        }
        if (at < rest.Length) parts.Add((rest[at..], LogTokenKind.Text));
        return parts;
    }
}
