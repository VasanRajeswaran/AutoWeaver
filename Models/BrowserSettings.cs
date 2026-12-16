using System.Text.Json.Serialization;

namespace AutoWeaver.Models;

/// <summary>Browser preferences are separate from workflow scripts and the browser's cookie profile.</summary>
public sealed class BrowserSettings
{
    public bool KeepServerWorkerRunningAfterStudioCloses { get; set; }
    public bool ShowRunShortcutHint { get; set; } = true;
    public int Version { get; set; } = 1;
    public string SelectedProfileId { get; set; } = "edge-default";
    public List<UserAgentProfile> Profiles { get; set; } = new();
    /// <summary>Imported VPN profile connected automatically before every workflow run; empty means no VPN.</summary>
    public string RunVpnProfileId { get; set; } = "";
    /// <summary>New and existing settings default to automatic rotation for workflow runs.</summary>
    public bool AutoRotateRunIdentity { get; set; } = true;
    /// <summary>Automatic runs keep native identity when true; otherwise rotate saved user-agent profiles.</summary>
    public bool UseNativeBrowserIdentity { get; set; } = true;
    public string RuntimeDefaultUserAgent { get; set; } = "";
    /// <summary>
    /// How replay drives the pointer. "auto": the real mouse while AutoWeaver is in front, browser input
    /// otherwise (never pauses for focus). "real": always the real mouse; AutoWeaver stays in front and
    /// pauses if it cannot. "browser": always browser input; the real mouse and other apps stay free.
    /// </summary>
    public string MouseMode { get; set; } = MouseModes.Automatic;
    /// <summary>Native tracker blocking; both levels keep website JavaScript and browser APIs enabled.</summary>
    public string TrackingProtectionLevel { get; set; } = "strict";
    /// <summary>"Randomize VPN for privacy": connect the studio browser to a random saved VPN server when AutoWeaver starts. Off by default.</summary>
    public bool RandomizeVpnOnStart { get; set; }
    /// <summary>
    /// Intelligent browser memory management: release the Studio browser when the Studio is empty and nothing needs it
    /// (it starts again on demand). Background browsers always end with their run.
    /// </summary>
    public bool ReleaseUnusedBrowser { get; set; } = true;
    /// <summary>Preferences › "Auto-group recorded steps by page": when recording finishes, the new (ungrouped) steps are put in
    /// groups by page (Page 1, Page 2, …). Off by default; the steps editor's Step tools menu can do it at any time.</summary>
    public bool AutoGroupStepsByPage { get; set; }
    [JsonIgnore] public UserAgentProfile? SelectedProfile => Profiles.FirstOrDefault(profile => profile.Id == SelectedProfileId);
}

public static class MouseModes
{
    public const string Automatic = "auto", RealOnly = "real", BrowserOnly = "browser";
    public static string Normalize(string? mode) => mode is RealOnly or BrowserOnly ? mode : Automatic;
}

public sealed class UserAgentProfile : ObservableModel
{
    private string _id = Guid.NewGuid().ToString("N"), _name = "Custom user agent", _userAgent = "";
    public string Id { get => _id; set => Set(ref _id, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>An empty value means the actual default UA captured from the current WebView2 runtime.</summary>
    public string UserAgent { get => _userAgent; set => Set(ref _userAgent, value); }
    private bool? _autoUpdateVersion;
    /// <summary>Null preserves legacy profiles: only exact generated templates opt in automatically.</summary>
    public bool? AutoUpdateVersion { get => _autoUpdateVersion; set => Set(ref _autoUpdateVersion, value); }
    public override string ToString() => Name;
}
