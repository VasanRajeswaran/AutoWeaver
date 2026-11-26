using System.IO;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Resolve a saved template once per session; never rewrite user settings or an active session.</summary>
public static class UserAgentVersions
{
    private static readonly Regex Token = new(@"\b(?:HeadlessChrome|Chrome|Chromium|Edg)/[0-9]+(?:\.[0-9]+){0,3}\b", RegexOptions.CultureInvariant);
    private static readonly Regex Major = new(@"\b(?:HeadlessChrome|Chrome|Chromium)/([0-9]+)\.", RegexOptions.CultureInvariant);

    public static bool ShouldUpdate(UserAgentProfile profile)
    {
        if (profile.AutoUpdateVersion is bool enabled) return enabled;
        if (string.IsNullOrEmpty(profile.UserAgent)) return false;
        // A legacy ID alone is insufficient: an edited/custom string must remain untouched.
        try
        {
            return UserAgentCatalog.Build(profile.UserAgent).Any(entry => entry.UserAgent == profile.UserAgent &&
                (profile.Id == entry.Id || Regex.IsMatch(profile.Id, "^" + Regex.Escape(entry.Id) + @"-[0-9]+$") ||
                 profile.Id == BrowserSettingsStore.ChromeWindowsProfileId && entry.Group == "Chrome" && entry.Id.Contains("-win-")));
        }
        catch (InvalidOperationException) { return false; }
    }

    public static void Validate(UserAgentProfile profile)
    {
        if (!ShouldUpdate(profile) || profile.UserAgent.Length == 0) return;
        if (!Major.IsMatch(profile.UserAgent) || Regex.IsMatch(profile.UserAgent, @"\b(?:Firefox|OPR|EdgA|EdgiOS|CriOS|Version)/"))
            throw new InvalidDataException("Automatic version matching supports desktop Chrome/Edge user-agent templates. Turn it off for other browser profiles.");
    }

    public static string Resolve(UserAgentProfile profile, string runtimeUserAgent)
    {
        Validate(profile);
        if (profile.UserAgent.Length == 0 || !ShouldUpdate(profile)) return profile.UserAgent;
        var match = Major.Match(runtimeUserAgent);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major) || major < 100)
            throw new InvalidDataException("The running Chromium browser version could not be read. No outdated version was substituted.");
        return Token.Replace(profile.UserAgent, token => (token.Value.StartsWith("Edg/", StringComparison.Ordinal) ? "Edg/" : "Chrome/") + major + ".0.0.0");
    }

    public static string EdgeRuntime(string version)
    {
        if (!Version.TryParse(version, out var parsed) || parsed.Major < 100)
            throw new InvalidDataException("Installed Edge returned an invalid version.");
        return $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{parsed.Major}.0.0.0 Safari/537.36 Edg/{parsed.Major}.0.0.0";
    }
}
