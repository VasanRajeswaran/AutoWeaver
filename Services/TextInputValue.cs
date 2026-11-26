namespace AutoWeaver.Services;
public static class TextInputValue
{
    // HTML single-line text inputs strip CR and LF; do not trim spaces or multiline content.
    public static string ForTarget(string value, string tag, string type) =>
        tag.Equals("input", StringComparison.OrdinalIgnoreCase) &&
        new[] { "text", "search", "tel", "url", "email", "password" }.Contains(type.ToLowerInvariant())
            ? value.Replace("\r", "").Replace("\n", "") : value;
}
