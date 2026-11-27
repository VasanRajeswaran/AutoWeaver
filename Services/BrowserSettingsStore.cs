using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Validated, atomic local storage for named user-agent profiles.</summary>
public sealed class BrowserSettingsStore
{
    public const string DefaultProfileId = "edge-default";
    public const string ChromeWindowsProfileId = "chrome-windows";
    public const string ChromeAndroidProfileId = "chrome-android";
    public const string CustomProfileId = "custom";
    public const int MaxProfiles = 5000;
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, MaxDepth = 16 };
    private static readonly Regex ProfileId = new(@"^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex ChromiumVersion = new(@"\b(?:Chrome|Chromium|Edg)/([0-9]+(?:\.[0-9]+){0,3})\b", RegexOptions.CultureInvariant);
    private static readonly Regex EdgeToken = new(@"\s+Edg(?:A|iOS)?/[0-9.]+", RegexOptions.CultureInvariant);

    public string FilePath { get; }
    public string? LastLoadWarning { get; private set; }

    public BrowserSettingsStore(string? path = null)
    {
        FilePath = Path.GetFullPath(path ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "browser-settings.json"));
    }

    /// <summary>Returns saved profiles unchanged. Invalid settings remain on disk for recovery.</summary>
    public BrowserSettings Load(string runtimeDefaultUserAgent)
    {
        LastLoadWarning = null;
        if (!File.Exists(FilePath)) return CreateDefaults(runtimeDefaultUserAgent);
        try
        {
            using var stream = File.OpenRead(FilePath);
            if (stream.Length > MaximumFileBytes) throw new InvalidDataException("Browser settings must be smaller than 8 MB.");
            var settings = JsonSerializer.Deserialize<BrowserSettings>(stream, Json) ?? throw new InvalidDataException("The browser settings file is empty.");
            Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            LastLoadWarning = $"Browser settings could not be loaded: {ex.Message} Runtime presets are available; the original file has been preserved.";
            return CreateDefaults(runtimeDefaultUserAgent);
        }
    }

    public void Save(BrowserSettings settings)
    {
        Validate(settings);
        var data = JsonSerializer.SerializeToUtf8Bytes(settings, Json);
        if (data.Length > MaximumFileBytes) throw new InvalidDataException("Browser settings must be smaller than 8 MB.");
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".browser-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(data);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
            LastLoadWarning = null;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Settings packages: the validated file <see cref="Save"/> would write, without writing it.</summary>
    internal static byte[] Serialize(BrowserSettings settings)
    {
        Validate(settings);
        var data = JsonSerializer.SerializeToUtf8Bytes(settings, Json);
        if (data.Length > MaximumFileBytes) throw new InvalidDataException("Browser settings must be smaller than 8 MB.");
        return data;
    }

    /// <summary>Workers must not replace damaged or missing run settings with direct/default traffic.</summary>
    public BrowserSettings LoadRequiredForRuns()
    {
        if (!File.Exists(FilePath)) throw new InvalidDataException("Open AutoWeaver once to initialize the user-agent profiles before running automatic jobs.");
        using var stream = File.OpenRead(FilePath);
        if (stream.Length > MaximumFileBytes) throw new InvalidDataException("Browser settings are too large. Review Preferences › Browser before running.");
        BrowserSettings settings;
        try { settings = JsonSerializer.Deserialize<BrowserSettings>(stream, Json) ?? throw new InvalidDataException("Browser settings are empty."); }
        catch (JsonException) { throw new InvalidDataException("Browser settings are damaged. Review Preferences › Browser before running; no connection was started."); }
        Validate(settings);
        return settings;
    }

    /// <summary>Explicitly resets saved profiles to presets derived from this installed browser runtime.</summary>
    public BrowserSettings ResetDefaults(string runtimeDefaultUserAgent)
    {
        var settings = CreateDefaults(runtimeDefaultUserAgent);
        Save(settings);
        return settings;
    }

    public static BrowserSettings CreateDefaults(string runtimeDefaultUserAgent)
    {
        ValidateUserAgent(runtimeDefaultUserAgent);
        if (string.IsNullOrEmpty(runtimeDefaultUserAgent)) throw new InvalidDataException("The browser runtime must be initialized before creating user-agent presets.");
        var version = ChromiumVersion.Match(runtimeDefaultUserAgent);
        if (!version.Success) throw new InvalidDataException("The default browser user agent does not contain a Chromium version for the presets.");
        var chromium = version.Groups[1].Value;
        var desktop = EdgeToken.Replace(runtimeDefaultUserAgent, "").Trim();
        var android = $"Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{chromium} Mobile Safari/537.36";
        return new BrowserSettings
        {
            RuntimeDefaultUserAgent = runtimeDefaultUserAgent,
            SelectedProfileId = DefaultProfileId,
            Profiles = new List<UserAgentProfile>
            {
                new() { Id = DefaultProfileId, Name = "Edge · runtime default", UserAgent = "" },
                new() { Id = ChromeWindowsProfileId, Name = "Chrome · Windows", UserAgent = desktop, AutoUpdateVersion = true }
            }
        };
    }

    public static void Validate(BrowserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Version != 1) throw new InvalidDataException("Only browser settings version 1 is supported.");
        ValidateTrackingProtection(settings.TrackingProtectionLevel);
        if (settings.Profiles == null || settings.Profiles.Count < 1 || settings.Profiles.Count > MaxProfiles) throw new InvalidDataException($"Keep between 1 and {MaxProfiles} user-agent profiles.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in settings.Profiles)
        {
            if (profile == null) throw new InvalidDataException("User-agent profiles cannot be null.");
            if (profile.Id == null || !ProfileId.IsMatch(profile.Id) || !ids.Add(profile.Id)) throw new InvalidDataException("Each user-agent profile needs a unique valid ID.");
            if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 80 || profile.Name.Any(char.IsControl)) throw new InvalidDataException("Profile names must contain 1–80 printable characters.");
            if (!names.Add(profile.Name.Trim())) throw new InvalidDataException("Give each user-agent profile a different name.");
            ValidateUserAgent(profile.UserAgent);
            UserAgentVersions.Validate(profile);
        }
        if (settings.SelectedProfileId == null || !ids.Contains(settings.SelectedProfileId)) throw new InvalidDataException("Select an existing user-agent profile.");
        ValidateUserAgent(settings.RuntimeDefaultUserAgent);
        if (settings.RunVpnProfileId == null || settings.RunVpnProfileId.Length > 0 && !ProfileId.IsMatch(settings.RunVpnProfileId))
            throw new InvalidDataException("The VPN profile for workflow runs has an invalid ID.");
    }

    public static void ValidateTrackingProtection(string? level)
    {
        if (level is not ("strict" or "balanced"))
            throw new InvalidDataException("Choose Strict or Balanced tracking protection. Both keep website JavaScript enabled.");
    }

    public static void ValidateUserAgent(string? userAgent)
    {
        if (userAgent == null) throw new InvalidDataException("User agent cannot be null. Use an empty string for the runtime default.");
        if (userAgent.Length == 0) return;
        if (string.IsNullOrWhiteSpace(userAgent)) throw new InvalidDataException("User agent cannot contain only spaces. Clear it to use the runtime default.");
        if (userAgent.Length > 2048) throw new InvalidDataException("User agent must be no longer than 2,048 characters.");
        if (userAgent.Any(character => character < 32 || character > 126)) throw new InvalidDataException("User agent must contain printable ASCII characters without line breaks or control characters.");
    }
}
