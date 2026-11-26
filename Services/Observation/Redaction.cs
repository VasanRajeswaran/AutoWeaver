using System.Text;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Removes secrets and personal data from observed URLs and page text before they are kept, shown, exported or given
/// to an AI model. Conservative: when in doubt a value is replaced. Applied at capture time, so nothing unredacted is
/// ever stored by the observation layer.
/// </summary>
public static class Redaction
{
    public const string Mask = "[redacted]";

    /// <summary>Query parameter names whose values are always removed (compared case-insensitively, also as suffixes such as "x_api_key").</summary>
    private static readonly string[] SecretNames =
    [
        "token", "access_token", "id_token", "refresh_token", "auth", "authorization", "key", "apikey", "api_key", "secret",
        "client_secret", "password", "passwd", "pwd", "pass", "session", "sessionid", "session_id", "sid", "jsessionid",
        "phpsessid", "code", "state", "nonce", "sig", "signature", "x-amz-signature", "x-amz-credential", "x-amz-security-token",
        "credential", "otp", "pin", "ticket", "assertion", "samlresponse", "jwt", "bearer", "cookie", "csrf", "xsrf",
        "csrf_token", "authenticity_token", "email", "e-mail", "phone", "mobile", "ssn", "card", "cardnumber", "cvv", "iban"
    ];

    private static readonly Regex Jwt = new(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}\b", RegexOptions.Compiled);
    private static readonly Regex BearerOrBasic = new(@"\b(Bearer|Basic|Token)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex KeyValueSecret = new(
        @"(?<name>[""']?\b(?:[A-Za-z0-9]*[_-])?(?:token|secret|password|passwd|pwd|api[_-]?key|apikey|access[_-]?key|auth|authorization|session(?:id)?|cookie|csrf|xsrf|otp|signature|sig)[""']?\s*[:=]\s*)(?<value>""[^""]*""|'[^']*'|[^\s,;&""'}]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Email = new(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);
    private static readonly Regex LongDigits = new(@"\b(?:\d[ -]?){13,19}\b", RegexOptions.Compiled);   // card-like numbers (Luhn-checked below)
    private static readonly Regex LongToken = new(@"\b[A-Za-z0-9_-]{32,}\b", RegexOptions.Compiled);   // opaque tokens, long hex/base64 IDs

    /// <summary>
    /// A URL safe to keep: user info removed, fragment removed, secret-looking query values and long opaque path segments
    /// replaced. Returns the input shape ("https://host/path?q=1&amp;token=[redacted]").
    /// </summary>
    public static string Url(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return "data:" + (url.IndexOf(',') is var c and > 5 ? url[5..Math.Min(c, 64)] : "") + ",…";
        if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return "blob:…";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Text(url, 300);
        var builder = new StringBuilder();
        builder.Append(uri.Scheme).Append("://").Append(uri.Host);
        if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port);
        foreach (var segment in uri.AbsolutePath.Split('/'))
        {
            if (segment.Length == 0) continue;
            var decoded = Uri.UnescapeDataString(segment);
            builder.Append('/').Append(LooksSecret(decoded) ? Mask : segment);
        }
        if (uri.AbsolutePath.EndsWith('/')) builder.Append('/');
        if (uri.Query.Length > 1)
        {
            builder.Append('?');
            var first = true;
            foreach (var pair in uri.Query[1..].Split('&'))
            {
                if (pair.Length == 0) continue;
                var eq = pair.IndexOf('=');
                var name = eq < 0 ? pair : pair[..eq];
                var value = eq < 0 ? "" : pair[(eq + 1)..];
                var decodedName = Uri.UnescapeDataString(name.Replace('+', ' '));
                var decodedValue = Uri.UnescapeDataString(value.Replace('+', ' '));
                if (!first) builder.Append('&');
                first = false;
                builder.Append(name);
                if (eq >= 0) builder.Append('=').Append(IsSecretName(decodedName) || LooksSecret(decodedValue) || Email.IsMatch(decodedValue) ? Mask : value);
            }
        }
        // The fragment is client-side only and often carries tokens (OAuth implicit flow): never kept.
        return builder.ToString();
    }

    /// <summary>Page or console text with secrets and personal data masked, cut to <paramref name="max"/> characters.</summary>
    public static string Text(string? text, int max = 2000)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var bounded = text.Length > max * 4 ? text[..(max * 4)] : text;   // bound the regex work first
        bounded = Jwt.Replace(bounded, Mask);
        bounded = BearerOrBasic.Replace(bounded, m => m.Groups[1].Value + " " + Mask);
        bounded = KeyValueSecret.Replace(bounded, m => m.Groups["name"].Value + Mask);
        bounded = Regex.Replace(bounded, @"https?://[^\s""'<>)]+", m => Url(m.Value));
        bounded = Email.Replace(bounded, Mask);
        bounded = LongDigits.Replace(bounded, m => Luhn(m.Value) ? Mask : m.Value);
        bounded = LongToken.Replace(bounded, m => LooksSecret(m.Value) ? Mask : m.Value);
        return bounded.Length > max ? bounded[..max] + "…" : bounded;
    }

    public static bool IsSecretName(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        foreach (var secret in SecretNames)
            if (n == secret || n.EndsWith("_" + secret, StringComparison.Ordinal) || n.EndsWith("-" + secret, StringComparison.Ordinal) || n.EndsWith(secret + "]", StringComparison.Ordinal)) return true;
        return n.Contains("token", StringComparison.Ordinal) || n.Contains("secret", StringComparison.Ordinal) || n.Contains("password", StringComparison.Ordinal) || n.Contains("apikey", StringComparison.Ordinal) || n.Contains("api_key", StringComparison.Ordinal);
    }

    /// <summary>A value that looks like a credential: a JWT, or a long opaque string mixing letters and digits.</summary>
    public static bool LooksSecret(string value)
    {
        if (value.Length < 24) return false;
        if (Jwt.IsMatch(value)) return true;
        if (value.Contains(' ') || value.Contains('.') && value.Split('.').All(p => p.All(char.IsLetter))) return false;
        var letters = value.Count(char.IsLetter); var digits = value.Count(char.IsDigit);
        var other = value.Length - letters - digits;
        if (other > value.Length / 4) return false;
        // Long words and slugs ("my-product-name-with-many-words") are not secrets: they need digits mixed in.
        return digits >= 4 && letters >= 4 || value.Length >= 40 && digits >= 2;
    }

    private static bool Luhn(string candidate)
    {
        var digits = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19) return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return sum % 10 == 0;
    }
}
