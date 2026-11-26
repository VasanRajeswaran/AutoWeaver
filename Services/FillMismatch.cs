namespace AutoWeaver.Services;

/// <summary>
/// Why a filled field did not keep the value, in words that never show the value itself (0.20.6). Run logs and reports
/// never contain fetched values, so before this an "API fill verification failed" error gave no hint of the cause.
/// </summary>
public static class FillMismatch
{
    public static string Describe(string? actual, string expected, int maxLength)
    {
        if (actual == null) return "The field could not be read back.";
        if (actual.Length == 0) return "The field was empty when it was checked: the page cleared it after it was filled.";
        if (maxLength > 0 && expected.Length > maxLength && expected.StartsWith(actual, StringComparison.Ordinal))
            return $"The field accepts at most {maxLength} characters and the value has {expected.Length}, so it was cut short.";
        if (actual.Trim() == expected.Trim())
        {
            if (actual.Length < expected.Length && expected.Contains(actual, StringComparison.Ordinal))
                return "The field is missing leading or trailing whitespace from the expected value.";
            if (actual.Length > expected.Length && actual.Contains(expected, StringComparison.Ordinal))
                return "The field contains additional leading or trailing whitespace.";
            return "The field differs in the type or placement of leading or trailing whitespace.";
        }
        if (Strip(actual) == Strip(expected))
            return "The field differs only in invisible characters (such as a byte-order mark or a zero-width space) that came with the value.";
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) return "The field differs only in upper and lower case: the page changes the case.";
        if (Core(actual) == Core(expected)) return "The field holds the same letters and digits with other spacing or punctuation: the page formats the value (an input mask).";
        if (expected.StartsWith(actual, StringComparison.Ordinal)) return $"The field kept only the first {actual.Length} of the value's {expected.Length} characters.";
        return $"The field holds something else ({actual.Length} characters; the fetched value has {expected.Length}). The page may have replaced it, or the step may point at another element than the one filled.";
    }

    private static string Strip(string s) => new(s.Where(c => c is not ('﻿' or '​' or '‌' or '‍' or '⁠' or '­')).ToArray());
    private static string Core(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
