using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Mapping;

/// <summary>
/// Runs asynchronous work one at a time from a timer (0.20.5): a call while the previous one is still running is skipped,
/// not queued, so repeated ticks never run competing work. Used on one thread (the UI thread), so no lock is needed.
/// </summary>
public sealed class SingleFlight
{
    private bool _running;
    /// <summary>True while a call is running.</summary>
    public bool Running => _running;
    /// <summary>Calls skipped because one was running (checks).</summary>
    public int Skipped { get; private set; }

    /// <summary>Runs <paramref name="work"/> unless a previous call is still running; true when it ran.</summary>
    public async Task<bool> RunAsync(Func<Task> work)
    {
        if (_running) { Skipped++; return false; }
        _running = true;
        try { await work(); return true; }
        finally { _running = false; }
    }
}

/// <summary>The outcome of mapping one capture: the records to keep and what happened to the rest.</summary>
public sealed record MappingResult(List<Dictionary<string, object?>> Records, int Invalid, int Duplicates, int Added, int Changed, int Unchanged, int Removed,
    IReadOnlyList<string> Problems);

/// <summary>
/// Information Mapping after values are read: field transformations, typed validation, duplicate handling by key
/// fields, and incremental comparison with the previous capture. Also turns a JSON API response into records. Pure
/// and deterministic; the engines only read raw values from the page or the response.
/// </summary>
public static class RecordMapper
{
    public const string ChangeField = "_change";
    public const string InvalidField = "_invalid";
    public const string KeyField = "_key";
    /// <summary>Marks the records of an incremental capture (it holds only new and changed records).</summary>
    public const string IncrementalField = "_incremental";

    // ------------------------------------------------------------------ transformations

    /// <summary>Applies a field's transformations in order. Unknown steps are refused when the step is saved, not here.</summary>
    public static string? Transform(string? value, IReadOnlyList<string>? steps, string? baseUrl = null)
    {
        if (steps == null || steps.Count == 0) return value;
        foreach (var step in steps)
        {
            var (name, arg) = Split(step);
            if (value == null && name != "default") continue;
            value = name switch
            {
                "trim" => value!.Trim(),
                "collapse" => Regex.Replace(value!, @"\s+", " ").Trim(),
                "lower" => value!.ToLowerInvariant(),
                "upper" => value!.ToUpperInvariant(),
                "digits" => new string(value!.Where(char.IsDigit).ToArray()),
                "number" => ParseNumber(value!) is { } n ? n.ToString(CultureInfo.InvariantCulture) : null,
                "absoluteUrl" => baseUrl != null && Uri.TryCreate(new Uri(baseUrl), value!, out var abs) ? abs.AbsoluteUri : value,
                "regex" => Regex.Match(value!, arg, RegexOptions.None, TimeSpan.FromMilliseconds(200)) is { Success: true } m ? (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value) : null,
                "replace" => arg.IndexOf("=>", StringComparison.Ordinal) is var i and >= 0 ? value!.Replace(arg[..i], arg[(i + 2)..], StringComparison.Ordinal) : value,
                "default" => string.IsNullOrWhiteSpace(value) ? arg : value,
                _ => value
            };
        }
        return value;
    }

    public static readonly string[] TransformNames = ["trim", "collapse", "lower", "upper", "digits", "number", "absoluteUrl", "regex", "replace", "default"];
    public static (string Name, string Arg) Split(string step) { var c = step.IndexOf(':'); return c < 0 ? (step, "") : (step[..c], step[(c + 1)..]); }

    /// <summary>"£1,299.50", "1.299,50 €", "12 %", "(42)" → a number. Both decimal conventions are recognised.</summary>
    public static decimal? ParseNumber(string text)
    {
        var t = text.Trim();
        var negative = t.StartsWith('(') && t.EndsWith(')') || t.StartsWith('-') || t.StartsWith('−');
        var digits = new string(t.Where(c => char.IsDigit(c) || c is '.' or ',').ToArray());
        if (digits.Length == 0 || !digits.Any(char.IsDigit)) return null;
        var lastDot = digits.LastIndexOf('.'); var lastComma = digits.LastIndexOf(',');
        // The last separator followed by 1–2 digits (or one of each kind) is the decimal point.
        char? decimalMark = null;
        if (lastDot >= 0 && lastComma >= 0) decimalMark = lastDot > lastComma ? '.' : ',';
        else if (lastDot >= 0 && digits.Length - lastDot - 1 is 1 or 2) decimalMark = '.';
        else if (lastComma >= 0 && digits.Length - lastComma - 1 is 1 or 2) decimalMark = ',';
        var normalised = new StringBuilder();
        for (var i = 0; i < digits.Length; i++)
        {
            var c = digits[i];
            if (char.IsDigit(c)) normalised.Append(c);
            else if (decimalMark == c && i == (c == '.' ? lastDot : lastComma)) normalised.Append('.');
        }
        return decimal.TryParse(normalised.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? negative ? -n : n : null;
    }

    // ------------------------------------------------------------------ validation

    /// <summary>Converts a value to its field type; null with a reason when it does not convert.</summary>
    public static (object? Value, string? Problem) Convert(string? value, string? type)
    {
        if (value == null || type is null or "" or "text") return (value, null);
        switch (type)
        {
            case "number": case "currency":
                return ParseNumber(value) is { } n ? (n, null) : (null, $"'{Cut(value)}' is not a number");
            case "percent":
                return ParseNumber(value) is { } p ? (p, null) : (null, $"'{Cut(value)}' is not a percentage");
            case "date":
                foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("en-GB"), CultureInfo.GetCultureInfo("en-US") })
                    if (DateTimeOffset.TryParse(value, culture, DateTimeStyles.AssumeUniversal, out var d)) return (d.ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture), null);
                return (null, $"'{Cut(value)}' is not a date");
            case "url":
                return Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? (u.AbsoluteUri, null) : (null, $"'{Cut(value)}' is not a web address");
            case "boolean":
                var b = value.Trim().ToLowerInvariant();
                return b is "true" or "yes" or "1" or "on" or "in stock" ? (true, null) : b is "false" or "no" or "0" or "off" or "out of stock" ? (false, null) : (null, $"'{Cut(value)}' is not yes or no");
            default: return (value, null);
        }
    }

    private static string Cut(string s) => s.Length > 40 ? s[..40] + "…" : s;

    /// <summary>
    /// Transforms, converts and validates raw records. Records that fail a type, a pattern or a required field are
    /// counted; <paramref name="onInvalid"/> decides whether they are dropped ("skip"), kept and marked ("keep"), or
    /// stop the step ("fail").
    /// </summary>
    public static (List<Dictionary<string, object?>> Records, int Invalid, List<string> Problems) Clean(IEnumerable<Dictionary<string, object?>> raw, IReadOnlyList<FetchField> fields, string? onInvalid, string? baseUrl)
    {
        var kept = new List<Dictionary<string, object?>>(); var invalid = 0; var problems = new List<string>();
        foreach (var record in raw)
        {
            var output = new Dictionary<string, object?>(record);
            var why = new List<string>();
            foreach (var field in fields)
            {
                if (!record.TryGetValue(field.Name, out var value) || value is List<string?>) continue;   // repeated lists are kept as read
                var text = Transform(value?.ToString(), field.Transforms, baseUrl);
                var (converted, problem) = Convert(text, field.Type);
                if (problem != null) why.Add($"{field.Name}: {problem}");
                else if (converted is string s && field.Pattern is { Length: > 0 } pattern && !Regex.IsMatch(s, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)))
                    why.Add($"{field.Name}: '{Cut(s)}' does not match the expected pattern");
                if (field.Required && (converted == null || converted is string { Length: 0 })) why.Add($"{field.Name}: missing");
                output[field.Name] = converted;
            }
            if (why.Count == 0) { kept.Add(output); continue; }
            invalid++;
            if (problems.Count < 10) problems.Add(string.Join("; ", why));
            if (onInvalid == "fail") throw new InvalidOperationException($"A captured record is not valid: {string.Join("; ", why)}. Check the mapping or the page.");
            if (onInvalid == "keep") { output[InvalidField] = string.Join("; ", why); kept.Add(output); }
        }
        return (kept, invalid, problems);
    }

    // ------------------------------------------------------------------ keys, duplicates, incremental

    /// <summary>A record's identity: its key fields (or every field except AutoWeaver's own), hashed.</summary>
    public static string KeyOf(Dictionary<string, object?> record, IReadOnlyList<string>? keyFields)
    {
        var parts = (keyFields is { Count: > 0 } ? (IEnumerable<string>)keyFields : record.Keys.Where(k => !k.StartsWith('_')).OrderBy(k => k, StringComparer.Ordinal))
            .Select(k => k + "=" + Normal(record.GetValueOrDefault(k)));
        return System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f", parts))))[..16].ToLowerInvariant();
    }

    /// <summary>A fingerprint of a record's content (everything except AutoWeaver's own fields).</summary>
    public static string ContentOf(Dictionary<string, object?> record) =>
        System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f", record.Where(p => !p.Key.StartsWith('_')).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + Normal(p.Value)))))).ToLowerInvariant();

    private static string Normal(object? v) => v switch
    {
        null => "",
        string s => Regex.Replace(s.Trim(), @"\s+", " "),
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        IEnumerable<string?> list => string.Join("|", list),
        _ => System.Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    /// <summary>
    /// Removes duplicates (same key; the first is kept) and, when <paramref name="previous"/> is given, compares with the
    /// previous capture: each record gets _change = added / changed / unchanged, and keys that disappeared are counted.
    /// Incremental captures keep only added and changed records.
    /// </summary>
    public static MappingResult Reconcile(List<Dictionary<string, object?>> records, IReadOnlyList<string>? keyFields, IReadOnlyDictionary<string, string>? previous, bool incremental, int invalid = 0, IReadOnlyList<string>? problems = null, string scope = "")
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Dictionary<string, object?>>();
        int duplicates = 0, added = 0, changed = 0, unchanged = 0;
        foreach (var record in records)
        {
            var key = KeyOf(record, keyFields);
            if (!seen.Add(key)) { duplicates++; continue; }
            record[KeyField] = key;
            if (previous == null) { result.Add(record); continue; }
            var change = !previous.TryGetValue(Scoped(scope, key), out var before) ? "added" : before == ContentOf(record) ? "unchanged" : "changed";
            record[ChangeField] = change;
            if (change == "added") added++; else if (change == "changed") changed++; else unchanged++;
            if (!incremental || change != "unchanged") result.Add(record);
        }
        var removed = previous == null ? 0 : previous.Keys.Count(k => !seen.Contains(k) && !seen.Contains(Unscoped(scope, k)));
        return new(result, invalid, duplicates, added, changed, unchanged, removed, problems ?? []);
    }

    /// <summary>A record key within one website (the comparison state stores keys per site).</summary>
    public static string Scoped(string scope, string key) => scope.Length == 0 ? key : scope + "\u001f" + key;
    private static string Unscoped(string scope, string key) => scope.Length > 0 && key.StartsWith(scope + "\u001f", StringComparison.Ordinal) ? key[(scope.Length + 1)..] : key;

    // ------------------------------------------------------------------ JSON responses

    /// <summary>
    /// Records from a JSON response: the list at <paramref name="itemsPath"/> (empty: the top level), each field read at
    /// its own path inside an item. Nested values become their JSON text. Bounded to <paramref name="maxItems"/>.
    /// </summary>
    public static List<Dictionary<string, object?>> FromJson(string json, string? itemsPath, IReadOnlyList<FetchField> fields, int maxItems)
    {
        using var doc = JsonDocument.Parse(json);
        var list = string.IsNullOrWhiteSpace(itemsPath) ? doc.RootElement : Observation.NetworkExpectations.Select(doc.RootElement, itemsPath) ?? throw new InvalidOperationException($"The response has no list at '{itemsPath}'.");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidOperationException($"'{(string.IsNullOrWhiteSpace(itemsPath) ? "the response" : itemsPath)}' is not a list.");
        var records = new List<Dictionary<string, object?>>();
        foreach (var item in list.EnumerateArray().Take(maxItems))
        {
            var record = new Dictionary<string, object?>();
            foreach (var field in fields)
            {
                var value = string.IsNullOrWhiteSpace(field.Path) ? item : Observation.NetworkExpectations.Select(item, field.Path);
                record[field.Name] = value switch
                {
                    null => null,
                    { ValueKind: JsonValueKind.Null } => null,
                    { ValueKind: JsonValueKind.String } v => v.GetString(),
                    { } v => v.GetRawText()
                };
            }
            records.Add(record);
        }
        return records;
    }

    /// <summary>The paths of a JSON sample, for the picker: every list (with its length) and every leaf inside the first item of each list.</summary>
    public static List<(string Path, string Kind, string Sample)> Describe(string json, int maxEntries = 200)
    {
        var entries = new List<(string, string, string)>();
        using var doc = JsonDocument.Parse(json);
        void Walk(JsonElement e, string path, int depth)
        {
            if (entries.Count >= maxEntries || depth > 8) return;
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject()) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, depth + 1);
                    break;
                case JsonValueKind.Array:
                    entries.Add((path, $"list of {e.GetArrayLength()}", ""));
                    if (e.GetArrayLength() > 0) Walk(e[0], path + "[0]", depth + 1);
                    break;
                default:
                    entries.Add((path, e.ValueKind.ToString().ToLowerInvariant(), Cut(e.ToString())));
                    break;
            }
        }
        Walk(doc.RootElement, "", 0);
        return entries;
    }
}
