using System.Text.RegularExpressions;
using AutoWeaver.Models;
using AutoWeaver.Services.Observation;

namespace AutoWeaver.Services.Navigation;

/// <summary>Exact: the recorded address. Equivalent: a different address shown to be the same destination. Ambiguous: not
/// proven either way (wait, or ask). Different: proven to be another page, record or account: the run must stop.</summary>
public enum NavigationVerdict { Exact, Equivalent, Ambiguous, Different }

/// <summary>The page reached is proven to be another page, record or account: the run stops (never repaired automatically).</summary>
public sealed class NavigationMismatchException(string message) : InvalidOperationException(message), AutoWeaver.Services.IWebsiteChange { public bool ActionPerformed => false; }

/// <summary>A verdict with a plain-English reason and the address parts that differed.</summary>
public sealed record NavigationMatch(NavigationVerdict Verdict, string Explanation, IReadOnlyList<string> Differences);

/// <summary>What the current page shows (read by the engine). Empty strings: not available (yet).</summary>
public sealed record PageIdentity(string Title, string Heading);

/// <summary>
/// Decides whether the page a workflow reached is the destination it recorded, from strongest evidence to weaker:
/// explicit rules for address parts, the recorded website, the address structure, then the page's identity (title and
/// main heading). Three different questions are kept apart: is it the same address (URL equality), is it the same page
/// (page identity), is it the same record (a meaningful address value). A changed meaningful value is accepted only
/// when the page itself proves it is the recorded destination; a contradiction stops the run. Deterministic and
/// explainable; it never guesses a URL.
/// </summary>
public static class NavigationMatcher
{
    /// <summary>Address values that are known to change between visits without changing the destination.</summary>
    private static readonly HashSet<string> EphemeralNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_", "ts", "timestamp", "time", "cb", "cachebuster", "cachebust", "nocache", "rnd", "rand", "random",
        "ei", "ved", "sei", "sa", "gclid", "fbclid", "msclkid", "dclid", "_ga", "_gl", "ref_src", "refsrc", "srsltid"
    };
    private static readonly Regex SignInPath = new(@"(^|/)(log-?in|sign-?in|auth|oauth2?|sso|saml|account/login|session/new)(/|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record Part(string Key, string Label, string Recorded, string Current);

    public static NavigationMatch Evaluate(Uri recorded, Uri current, NavigationIntent intent, PageIdentity? page)
    {
        if (!SameOrigin(recorded, current))
            return new(NavigationVerdict.Different, $"The page is on {current.Authority}, not the recorded website {recorded.Authority}.", ["website"]);
        var recordedRoute = Route(recorded); var currentRoute = Route(current);
        if (SignInPath.IsMatch(currentRoute) && !SignInPath.IsMatch(recordedRoute))
            return new(NavigationVerdict.Different, "The website shows a sign-in page instead of the recorded destination (the session may have expired). Sign in again, then rerun.", ["sign-in"]);
        var parts = Differences(recorded, current, recordedRoute, currentRoute);
        if (parts.Count == 0) return new(NavigationVerdict.Exact, "The recorded address is open.", []);
        var names = parts.Select(p => p.Label).ToList();

        string RuleFor(Part p) => intent.Parts.FirstOrDefault(r => string.Equals(r.Name, p.Key, StringComparison.OrdinalIgnoreCase))?.Rule ?? "auto";
        var mustMatch = parts.FirstOrDefault(p => RuleFor(p) == "mustMatch");
        if (mustMatch != null)
            return new(NavigationVerdict.Different, $"The {mustMatch.Label} changed ({Show(mustMatch.Recorded)} → {Show(mustMatch.Current)}) and this workflow requires it to stay the same. The run stopped instead of acting on another record.", names);
        var ask = parts.FirstOrDefault(p => RuleFor(p) == "ask");
        if (ask != null)
            return new(NavigationVerdict.Ambiguous, $"The {ask.Label} changed ({Show(ask.Recorded)} → {Show(ask.Current)}); this workflow asks before continuing in that case.", names);

        var meaningful = parts.Where(p => RuleFor(p) != "mayVary" && Kind(p) == "meaningful").ToList();
        var transient = parts.Except(meaningful).ToList();
        var identity = Identity(intent, page);
        if (identity.Contradiction is { } contradiction)
            return new(NavigationVerdict.Different, $"The address changed ({Describe(parts)}) and the page shows {contradiction}. It is not the recorded destination.", names);
        if (meaningful.Count == 0)
            return new(NavigationVerdict.Equivalent, $"Only values that change on every visit differ ({Describe(transient)}); the destination is the recorded one{(identity.Confirmed is { } c ? $" ({c})" : "")}.", names);
        if (identity.Confirmed is { } confirmed)
            return new(NavigationVerdict.Equivalent, $"The {string.Join(" and ", meaningful.Select(p => $"{p.Label} ({Show(p.Recorded)} → {Show(p.Current)})"))} changed, but {confirmed}, as recorded.", names);
        return new(NavigationVerdict.Ambiguous, identity.Recorded
            ? $"The {Describe(meaningful)} changed and the page's identity cannot be confirmed yet."
            : $"The {Describe(meaningful)} changed, and no page identity was recorded to confirm it is the same destination.", names);
    }

    private static string Describe(IEnumerable<Part> parts) => string.Join(", ", parts.Select(p => p.Label));
    private static string Show(string value) => value.Length == 0 ? "none" : Redaction.LooksSecret(value) ? Redaction.Mask : value.Length > 40 ? value[..40] + "…" : value;

    /// <summary>meaningful (may identify a record), session (security values) or ephemeral (cache busters, tracking).</summary>
    private static string Kind(Part p)
    {
        var name = p.Key.StartsWith("path:", StringComparison.Ordinal) ? "" : p.Key;
        if (name.Length > 0 && (EphemeralNames.Contains(name) || name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase))) return "ephemeral";
        if (name.Length > 0 && Redaction.IsSecretName(name)) return "session";
        if (Redaction.LooksSecret(p.Recorded) || Redaction.LooksSecret(p.Current)) return "session";
        return "meaningful";
    }

    private sealed record IdentityResult(bool Recorded, string? Confirmed, string? Contradiction);

    /// <summary>
    /// The page's identity against the recording. The main heading decides when it was recorded (titles often carry
    /// counts or the site name); otherwise the title. Missing current values: not decided yet.
    /// </summary>
    private static IdentityResult Identity(NavigationIntent intent, PageIdentity? page)
    {
        var heading = Normalise(intent.Heading); var title = Normalise(intent.Title);
        if (heading.Length == 0 && title.Length == 0) return new(false, null, null);
        if (page == null) return new(true, null, null);
        if (heading.Length > 0)
        {
            var now = Normalise(page.Heading);
            if (now.Length == 0) return new(true, null, null);
            return now == heading ? new(true, $"the page heading is still '{Cut(intent.Heading)}'", null)
                : new(true, null, $"the heading '{Cut(page.Heading)}', not the recorded '{Cut(intent.Heading)}'");
        }
        var currentTitle = Normalise(page.Title);
        if (currentTitle.Length == 0) return new(true, null, null);
        return currentTitle == title ? new(true, $"the page title is still '{Cut(intent.Title)}'", null)
            : new(true, null, $"the title '{Cut(page.Title)}', not the recorded '{Cut(intent.Title)}'");
    }

    private static string Cut(string s) { s = Regex.Replace(s.Trim(), @"\s+", " "); return s.Length > 60 ? s[..60] + "…" : s; }
    internal static string Normalise(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim().ToLowerInvariant();

    private static bool SameOrigin(Uri a, Uri b) => a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    /// <summary>The page path, plus a single-page-app route kept in the fragment ("#/reports/7").</summary>
    private static string Route(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        var fragment = uri.Fragment;
        if (fragment.StartsWith("#/", StringComparison.Ordinal) || fragment.StartsWith("#!/", StringComparison.Ordinal))
            path += "/#" + fragment.TrimStart('#', '!').TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static List<Part> Differences(Uri recorded, Uri current, string recordedRoute, string currentRoute)
    {
        var parts = new List<Part>();
        var a = recordedRoute.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var b = currentRoute.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (a.Length != b.Length) parts.Add(new("path", "page path", recordedRoute, currentRoute));
        else
            for (var i = 0; i < a.Length; i++)
                if (!string.Equals(Uri.UnescapeDataString(a[i]), Uri.UnescapeDataString(b[i]), StringComparison.Ordinal))
                    parts.Add(new($"path:{i + 1}", $"path segment {i + 1} (after /{string.Join("/", a.Take(i))})".Replace("(after /)", "(first)"), a[i], b[i]));
        var qa = Query(recorded); var qb = Query(current);
        foreach (var name in qa.Keys.Union(qb.Keys, StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            var va = qa.GetValueOrDefault(name, ""); var vb = qb.GetValueOrDefault(name, "");
            if (va != vb) parts.Add(new(name, $"'{name}' value", va, vb));
        }
        return parts;
    }

    private static Dictionary<string, string> Query(Uri uri)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (uri.Query.Length <= 1) return result;
        foreach (var pair in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result[name] = result.TryGetValue(name, out var existing) ? existing + "," + value : value;   // repeated names compare as a list
        }
        return result;
    }
}
