using AutoWeaver.Models;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>A typed workflow value. Text holds the invariant representation (numbers "119.99", dates ISO 8601 UTC).</summary>
public sealed record WorkflowValue(string Type, string Text)
{
    public const string String = "string", Number = "number", Boolean = "boolean", DateTime = "datetime",
        Json = "json", Array = "array", File = "file", Null = "null";
    public static readonly WorkflowValue NullValue = new(Null, "");
    public static WorkflowValue Of(string? text) => text == null ? NullValue : new(String, text);
    public static WorkflowValue Of(decimal number) => new(Number, number.ToString(CultureInfo.InvariantCulture));
    public static WorkflowValue Of(bool value) => new(Boolean, value ? "true" : "false");
    public static WorkflowValue Of(DateTimeOffset value) => new(DateTime, value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    public static WorkflowValue OfFile(string path) => new(File, path);
    public static WorkflowValue OfJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new(String, element.GetString()!),
        JsonValueKind.Number => new(Number, element.GetRawText()),
        JsonValueKind.True => Of(true), JsonValueKind.False => Of(false),
        JsonValueKind.Null or JsonValueKind.Undefined => NullValue,
        JsonValueKind.Array => new(Array, element.GetRawText()),
        _ => new(Json, element.GetRawText())
    };
    public static WorkflowValue OfArray(IEnumerable<string> items) => new(Array, JsonSerializer.Serialize(items));
    public bool IsNull => Type == Null;
    public override string ToString() => Text;
}

/// <summary>
/// The variables of one run: typed, with dotted names (change.currentValue, download.filePath, workflow.executionId).
/// Flat names (order_number) are shared with the classic runtime variables. An unknown reference is always an error:
/// a template never silently becomes an empty string.
/// </summary>
public sealed class WorkflowVariables
{
    public const int MaximumNameLength = 128;
    public const int MaximumValueCharacters = 1_000_000;
    private static readonly Regex NamePattern = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant);
    /// <summary>{{name}} or {{dotted.name}}.</summary>
    public static readonly Regex Reference = new(@"\{\{([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\}\}", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, WorkflowValue> _values = new(StringComparer.Ordinal);
    private readonly IDictionary<string, string>? _classic;
    private readonly Dictionary<string, Func<WorkflowValue>> _dynamic = new(StringComparer.Ordinal);

    private readonly HashSet<string> _protected = new(StringComparer.Ordinal);

    /// <param name="classic">The run's classic runtime variables (flat names); flat assignments are written there too.
    /// Values already present (supplied when the run started: possibly passwords) are never shown in traces or logs.</param>
    public WorkflowVariables(IDictionary<string, string>? classic = null)
    {
        _classic = classic;
        if (classic != null) foreach (var name in classic.Keys) _protected.Add(name);
    }
    /// <summary>Whether a value was supplied at run start (runtime input) and must stay out of logs and traces.</summary>
    public bool IsProtected(string name) => _protected.Contains(name);
    /// <summary>A runtime value supplied after the start (on Resume, 0.20.4) is protected like one supplied at the start.</summary>
    public void Protect(string name) => _protected.Add(name);

    /// <summary>
    /// The {{name}} runtime inputs these steps use that nothing supplies: not given (<paramref name="supplied"/>), not set by
    /// a step of the workflow (Set variable, a condition branch, Data Fetch fields), not extracted by an earlier step. The
    /// Studio asks for them before a run starts and, from 0.20.4, on Resume after paused edits. <paramref name="bindings"/>
    /// is the text of a step that can hold runtime references. In order of first use, each name once.
    /// </summary>
    public static List<string> MissingInputs(IEnumerable<WorkflowStep> steps, IEnumerable<string> supplied, Func<WorkflowStep, string> bindings)
    {
        var all = steps.ToList();
        var defined = new HashSet<string>(supplied, StringComparer.Ordinal);
        foreach (var step in all) foreach (var name in WorkflowLogic.DefinedVariables(step)) defined.Add(name);
        var missing = new List<string>();
        foreach (var step in all.Where(s => s.Enabled))
        {
            foreach (Match match in FlatReference.Matches(bindings(step)))
                if (!defined.Contains(match.Groups[1].Value) && !missing.Contains(match.Groups[1].Value)) missing.Add(match.Groups[1].Value);
            if (step.Kind == "extract") defined.Add(ExtractName(step.Value));
        }
        return missing;
    }

    /// <summary>
    /// The variable an Extract step fills, read as the Studio engine reads it: trimmed, with or without braces (0.20.5).
    /// Before, "{{order}}" counted as a variable named "{{order}}", so a later {{order}} was asked for at the start and on
    /// Resume, and the Studio then wrote the typed value into the steps that use it and saved the workflow.
    /// </summary>
    public static string ExtractName(string? value)
    {
        var name = (value ?? "").Trim();
        if (name.StartsWith("{{", StringComparison.Ordinal) && name.EndsWith("}}", StringComparison.Ordinal) && name.Length > 4) return name[2..^2];
        // Single braces too: the Background engine accepted "{order}" before 0.20.5 (review 0.20.5: no regression).
        return name.StartsWith('{') && name.EndsWith('}') && name.Length > 2 && !name[1..^1].Contains('{') && !name[1..^1].Contains('}') ? name[1..^1] : name;
    }
    private static readonly Regex FlatReference = new(@"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}", RegexOptions.CultureInvariant);

    public static bool IsValidName(string? name) => name != null && name.Length <= MaximumNameLength && NamePattern.IsMatch(name);
    public static void ValidateName(string? name)
    {
        if (!IsValidName(name)) throw new InvalidDataException($"'{name}' is not a valid variable name. Use letters, numbers and underscores, with dots between parts (for example change.currentValue).");
    }
    public IReadOnlyDictionary<string, WorkflowValue> Values => _values;

    /// <summary>A value computed when read, such as page.url or now.</summary>
    public void SetDynamic(string name, Func<WorkflowValue> value) { ValidateName(name); _dynamic[name] = value; }

    public void Set(string name, WorkflowValue value)
    {
        ValidateName(name);
        if (value.Text.Length > MaximumValueCharacters) throw new InvalidDataException($"Variable '{name}' is too large (maximum {MaximumValueCharacters:N0} characters).");
        _values[name] = value;
        if (_classic != null && !name.Contains('.')) _classic[name] = value.Text;
    }
    public void Set(string name, string text) => Set(name, WorkflowValue.Of(text));
    public void Set(string name, bool value) => Set(name, WorkflowValue.Of(value));
    public void Set(string name, decimal value) => Set(name, WorkflowValue.Of(value));
    public void Remove(string name) { _values.Remove(name); }
    /// <summary>Removes every variable under a prefix (download.*) so a new result never mixes with an older one.</summary>
    public void ClearPrefix(string prefix)
    {
        foreach (var key in _values.Keys.Where(k => k == prefix || k.StartsWith(prefix + ".", StringComparison.Ordinal)).ToArray()) _values.Remove(key);
    }

    public bool TryGet(string name, out WorkflowValue value)
    {
        if (_values.TryGetValue(name, out value!)) return true;
        if (_dynamic.TryGetValue(name, out var compute)) { value = compute(); return true; }
        if (_classic != null && !name.Contains('.') && _classic.TryGetValue(name, out var text)) { value = WorkflowValue.Of(text); return true; }
        // A path into a JSON value: api.body.price where api.body holds {"price":12}.
        var dot = name.LastIndexOf('.');
        while (dot > 0)
        {
            var prefix = name[..dot];
            if (_values.TryGetValue(prefix, out var container) && container.Type is WorkflowValue.Json or WorkflowValue.Array)
            {
                try
                {
                    using var document = JsonDocument.Parse(container.Text, new JsonDocumentOptions { MaxDepth = 64 });
                    var element = document.RootElement;
                    foreach (var part in name[(dot + 1)..].Split('.'))
                    {
                        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(part, out var child)) element = child;
                        else if (element.ValueKind == JsonValueKind.Array && part.StartsWith('_') && int.TryParse(part[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < element.GetArrayLength()) element = element[index];
                        else { value = null!; return false; }
                    }
                    value = WorkflowValue.OfJson(element.Clone());
                    return true;
                }
                catch (JsonException) { value = null!; return false; }
            }
            dot = prefix.LastIndexOf('.');
        }
        value = null!;
        return false;
    }

    public WorkflowValue Get(string name) => TryGet(name, out var value) ? value
        : throw new InvalidOperationException($"Variable '{name}' is not defined at this point of the run. Check the step that should set it, or its spelling.");

    /// <summary>Replaces {{references}} in text. Unknown names are an error, never an empty string.</summary>
    public string Resolve(string template) => Reference.Replace(template, match => Get(match.Groups[1].Value).Text);

    /// <summary>Like <see cref="Resolve"/> but inserts each value JSON-escaped (inside quotes) or as a JSON literal (outside quotes).</summary>
    public string ResolveJson(string template)
    {
        var output = new StringBuilder(template.Length + 64);
        var inString = false; var escaped = false; var last = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == '"') { inString = false; continue; }
            }
            else if (c == '"') { inString = true; continue; }
            if (c != '{' || i + 1 >= template.Length || template[i + 1] != '{') continue;
            var match = Reference.Match(template, i);
            if (!match.Success || match.Index != i) continue;
            output.Append(template, last, i - last);
            var value = Get(match.Groups[1].Value);
            if (inString) output.Append(JsonEncodedText.Encode(value.Text).ToString());
            else output.Append(value.Type switch
            {
                WorkflowValue.Number when decimal.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) => value.Text,
                WorkflowValue.Boolean => value.Text,
                WorkflowValue.Null => "null",
                WorkflowValue.Json or WorkflowValue.Array => value.Text,
                _ => JsonSerializer.Serialize(value.Text)
            });
            last = i + match.Length; i = last - 1;
        }
        output.Append(template, last, template.Length - last);
        var json = output.ToString();
        try { using var _ = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException) { throw new InvalidDataException("The JSON body is not valid JSON after inserting its variables. Check its quotes and commas."); }
        return json;
    }

    /// <summary>Converts an assignment's template to a typed value.</summary>
    public WorkflowValue Evaluate(string template, string type)
    {
        // A template that is exactly one reference keeps that variable's type.
        var only = Reference.Match(template.Trim());
        if (type == "auto" && only.Success && only.Length == template.Trim().Length) return Get(only.Groups[1].Value);
        var text = Resolve(template);
        return type switch
        {
            "text" or "string" => WorkflowValue.Of(text),
            "number" => ValueConversion.TryNumber(text, out var number) ? WorkflowValue.Of(number) : throw new InvalidDataException($"'{Trim(text)}' is not a number."),
            "boolean" => ValueConversion.TryBoolean(text, out var flag) ? WorkflowValue.Of(flag) : throw new InvalidDataException($"'{Trim(text)}' is not true or false."),
            "date" or "datetime" => ValueConversion.TryDate(text, out var date) ? WorkflowValue.Of(date) : throw new InvalidDataException($"'{Trim(text)}' is not a date."),
            "json" => ParseJson(text),
            "null" => WorkflowValue.NullValue,
            _ => decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && !text.Trim().StartsWith('+') ? WorkflowValue.Of(n)
                : ValueConversion.TryBoolean(text, out var b) && text.Trim().Length is 4 or 5 ? WorkflowValue.Of(b) : WorkflowValue.Of(text)
        };
    }
    private static WorkflowValue ParseJson(string text)
    {
        try { using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 }); return WorkflowValue.OfJson(document.RootElement.Clone()); }
        catch (JsonException) { throw new InvalidDataException("The value is not valid JSON."); }
    }
    internal static string Trim(string text) => text.Length <= 60 ? text : text[..57] + "…";

    /// <summary>Every {{reference}} name used in a template.</summary>
    public static IEnumerable<string> ReferencedNames(string? template) =>
        template == null ? [] : Reference.Matches(template).Select(m => m.Groups[1].Value);
}

/// <summary>Culture-explicit conversions used by conditions and change detection.</summary>
public static class ValueConversion
{
    public static bool TryNumber(string? text, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        // Numbers shown on pages: "1,299.50", "1.299,50", "12 %", "−4".
        var price = PriceParser.Parse(trimmed);
        if (price.Amount is { } amount) { value = amount; return true; }
        return false;
    }
    public static bool TryBoolean(string? text, out bool value)
    {
        value = false;
        switch (text?.Trim().ToLowerInvariant())
        {
            case "true" or "yes" or "1" or "on": value = true; return true;
            case "false" or "no" or "0" or "off": return true;
            default: return false;
        }
    }
    public static bool TryDate(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value)) return true;
        // Common written forms: 15/11/2026 (day first, UK) and 15 Nov 2026.
        foreach (var format in new[] { "dd/MM/yyyy", "d/M/yyyy", "dd/MM/yyyy HH:mm", "d MMM yyyy", "d MMMM yyyy", "dd MMM yyyy", "yyyy-MM-dd HH:mm" })
            if (DateTimeOffset.TryParseExact(t, format, CultureInfo.GetCultureInfo("en-GB"), DateTimeStyles.AssumeLocal, out value)) { value = value.ToUniversalTime(); return true; }
        return false;
    }
    /// <summary>"7d", "12h", "30m", "2w" or a number of days.</summary>
    public static bool TryPeriod(string? text, out TimeSpan value)
    {
        value = default;
        var m = Regex.Match(text?.Trim() ?? "", @"^(\d+(?:\.\d+)?)\s*(m|min|minutes?|h|hours?|d|days?|w|weeks?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)) return false;
        var unit = m.Groups[2].Value.ToLowerInvariant();
        value = unit.StartsWith('m') ? TimeSpan.FromMinutes(amount) : unit.StartsWith('h') ? TimeSpan.FromHours(amount) : unit.StartsWith('w') ? TimeSpan.FromDays(7 * amount) : TimeSpan.FromDays(amount);
        return value <= TimeSpan.FromDays(3650);
    }
}

/// <summary>A price or amount read from page text.</summary>
public readonly record struct ParsedPrice(decimal? Amount, string Currency)
{
    public bool HasCurrency => Currency.Length > 0;
}

/// <summary>
/// Reads amounts such as "£129.99", "€1.299,00", "1 299,50 EUR", "USD 12", "-$4.10". The currency is reported as an
/// ISO code where it is recognised; amounts in different currencies are never treated as comparable.
/// </summary>
public static class PriceParser
{
    private static readonly (string Symbol, string Code)[] Symbols =
    [
        ("US$", "USD"), ("A$", "AUD"), ("C$", "CAD"), ("NZ$", "NZD"), ("HK$", "HKD"), ("£", "GBP"), ("€", "EUR"), ("$", "USD"), ("¥", "JPY"),
        ("₹", "INR"), ("₩", "KRW"), ("₽", "RUB"), ("₺", "TRY"), ("₪", "ILS"), ("₫", "VND"), ("฿", "THB"), ("zł", "PLN"), ("kr", "SEK"), ("CHF", "CHF")
    ];
    private static readonly HashSet<string> Codes = new(StringComparer.OrdinalIgnoreCase)
    { "GBP", "EUR", "USD", "JPY", "INR", "AUD", "CAD", "NZD", "CHF", "SEK", "NOK", "DKK", "PLN", "CZK", "HUF", "CNY", "HKD", "SGD", "ZAR", "BRL", "MXN", "KRW", "TRY", "ILS", "AED", "SAR", "THB", "VND", "RUB" };
    private static readonly Regex Number = new(@"[-−–]?\s*\d[\d\s.,'’  ]*", RegexOptions.CultureInvariant);

    public static ParsedPrice Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 400) return new(null, "");
        var t = text.Trim();
        var currency = "";
        foreach (Match code in Regex.Matches(t, @"\b[A-Z]{3}\b", RegexOptions.CultureInvariant))
            if (Codes.Contains(code.Value)) { currency = code.Value.ToUpperInvariant(); break; }
        if (currency.Length == 0)
            foreach (var (symbol, code) in Symbols)
                if (t.Contains(symbol, StringComparison.Ordinal)) { currency = code; break; }
        var match = Number.Match(t);
        if (!match.Success) return new(null, currency);
        var raw = match.Value.Trim().TrimEnd('.', ',', '\'', '’', ' ', ' ', ' ');
        var negative = raw.StartsWith('-') || raw.StartsWith('−') || raw.StartsWith('–') || Regex.IsMatch(t, @"^[-−–]\s*\D{0,4}\d");
        var digits = raw.TrimStart('-', '−', '–').Replace(" ", "").Replace(" ", "").Replace(" ", "").Replace("'", "").Replace("’", "");
        int lastDot = digits.LastIndexOf('.'), lastComma = digits.LastIndexOf(',');
        string normalized;
        if (lastDot >= 0 && lastComma >= 0)
            normalized = lastDot > lastComma ? digits.Replace(",", "") : digits.Replace(".", "").Replace(',', '.');
        else if (lastComma >= 0)
        {
            // "1,299" / "1,299,000" (thousands) versus "12,50" (decimal comma).
            var groups = digits.Split(',');
            var thousands = groups.Length >= 2 && groups[0].Length is >= 1 and <= 3 && groups.Skip(1).All(g => g.Length == 3);
            if (thousands) normalized = digits.Replace(",", "");
            else if (groups.Length == 2) normalized = digits.Replace(',', '.');
            else return new(null, currency);
        }
        else if (digits.Count(c => c == '.') > 1) normalized = digits.Replace(".", "");
        else normalized = digits;
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)) return new(null, currency);
        return new(negative ? -amount : amount, currency);
    }

    public static string Format(decimal amount, string currency)
    {
        var symbol = currency switch { "GBP" => "£", "EUR" => "€", "USD" => "$", "JPY" => "¥", "INR" => "₹", _ => "" };
        var sign = amount < 0 ? "-" : "";
        var digits = Math.Abs(amount).ToString(currency == "JPY" ? "0" : "0.00", CultureInfo.InvariantCulture);
        return symbol.Length > 0 ? sign + symbol + digits : sign + digits + (currency.Length > 0 ? " " + currency : "");
    }
}
