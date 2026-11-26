using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace AutoWeaver.Services;

public enum EngineUpdateState { NotChecked, Checking, UpToDate, UpdateAvailable, Failed }

public sealed record EngineRelease(Version Version, string Tag, DateTimeOffset? Published, string Url);

public sealed record EngineUpdateResult(
    EngineUpdateState State,
    Version? Latest = null,
    IReadOnlyList<EngineRelease>? NewerReleases = null,
    Version? LatestDotNetPackage = null,
    DateTimeOffset? CheckedAt = null,
    string? Error = null)
{
    public IReadOnlyList<EngineRelease> Newer => NewerReleases ?? [];
    /// <summary>True when the newest driver release has also been published as the .NET package this app uses.</summary>
    public bool DotNetPackageReady => Latest != null && LatestDotNetPackage != null && LatestDotNetPackage >= Latest;
}

/// <summary>
/// Reports the automation engine bundled with this build (read from the shipped driver) and compares it with
/// the releases published at github.com/Kaliiiiiiiiii-Vinyzu/patchright. Only public release metadata is
/// requested; nothing about the user or their workflows is sent.
/// </summary>
public static class EngineUpdateService
{
    public const string RepositoryUrl = "https://github.com/Kaliiiiiiiiii-Vinyzu/patchright";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    private const string ReleasesApi = "https://api.github.com/repos/Kaliiiiiiiiii-Vinyzu/patchright/releases?per_page=30";
    private const string NuGetIndex = "https://api.nuget.org/v3-flatcontainer/patchright/index.json";

    private static readonly HttpClient Http = CreateClient();
    private static readonly object Gate = new();
    private static Task<EngineUpdateResult>? _inFlight;
    private static (string Name, Version? Version)? _installed;

    public static EngineUpdateResult Current { get; private set; } = new(EngineUpdateState.NotChecked);
    /// <summary>Raised on a thread-pool thread whenever <see cref="Current"/> changes.</summary>
    public static event Action<EngineUpdateResult>? Changed;

    public static string EngineName => Installed.Name;
    public static Version? InstalledVersion => Installed.Version;
    public static string InstalledDescription => InstalledVersion == null ? EngineName : $"{EngineName} {InstalledVersion.ToString(3)}";

    private static (string Name, Version? Version) Installed => _installed ??= ReadInstalled();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        // GitHub rejects requests without a User-Agent. Keep it generic.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AutoWeaver-engine-update-check");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static (string, Version?) ReadInstalled()
    {
        // The driver shipped next to the app is what actually runs, so prefer it over the assembly metadata.
        try
        {
            var manifest = Path.Combine(AppContext.BaseDirectory, ".playwright", "package", "package.json");
            if (File.Exists(manifest))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var version = doc.RootElement.TryGetProperty("version", out var v) ? ParseVersion(v.GetString()) : null;
                return (name.StartsWith("patchright", StringComparison.OrdinalIgnoreCase) ? "Patchright" : "Playwright", version);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        var assembly = typeof(Microsoft.Playwright.IPlaywright).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var company = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "";
        return (company.Contains("patched", StringComparison.OrdinalIgnoreCase) ? "Patchright" : "Playwright", ParseVersion(info) ?? assembly.GetName().Version);
    }

    internal static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(core, out var version) ? new Version(version.Major, version.Minor, Math.Max(version.Build, 0)) : null;
    }

    /// <summary>Checks for a newer engine. Concurrent callers share one request.</summary>
    public static Task<EngineUpdateResult> CheckAsync(CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (_inFlight is { IsCompleted: false } running) return running;
            Publish(Current with { State = EngineUpdateState.Checking, Error = null });
            return _inFlight = Task.Run(() => RunCheckAsync(ct), ct);
        }
    }

    private static async Task<EngineUpdateResult> RunCheckAsync(CancellationToken ct)
    {
        EngineUpdateResult result;
        try
        {
            var releasesTask = FetchReleasesAsync(ct);
            var nugetTask = FetchLatestNuGetAsync(ct);
            var releases = await releasesTask;
            Version? nuget = null;
            try { nuget = await nugetTask; } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { }
            if (releases.Count == 0) throw new InvalidDataException("No published releases were found.");
            var latest = releases.Max(r => r.Version)!;
            var installed = InstalledVersion;
            var newer = installed == null ? releases : releases.Where(r => r.Version > installed).OrderByDescending(r => r.Version).ToList();
            var state = installed != null && latest <= installed ? EngineUpdateState.UpToDate : EngineUpdateState.UpdateAvailable;
            result = new(state, latest, newer, nuget, DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            var message = ex is TaskCanceledException ? "The update server did not respond in time." : ex.Message;
            result = Current with { State = EngineUpdateState.Failed, CheckedAt = DateTimeOffset.Now, Error = message };
        }
        Publish(result);
        return result;
    }

    private static async Task<List<EngineRelease>> FetchReleasesAsync(CancellationToken ct)
    {
        using var response = await Http.GetAsync(ReleasesApi, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode == System.Net.HttpStatusCode.Forbidden
                ? "GitHub's request limit was reached. Try again later."
                : $"GitHub returned {(int)response.StatusCode} {response.ReasonPhrase}.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<EngineRelease>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            var tag = item.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (ParseVersion(tag) is not { } version) continue;
            DateTimeOffset? published = item.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.GetString(), out var at) ? at : null;
            var url = item.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesUrl : ReleasesUrl;
            list.Add(new(version, tag, published, url));
        }
        return list;
    }

    private static async Task<Version?> FetchLatestNuGetAsync(CancellationToken ct)
    {
        using var response = await Http.GetAsync(NuGetIndex, ct);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetString()).Where(v => v != null && !v.Contains('-'))
            .Select(ParseVersion).Where(v => v != null).Max();
    }

    private static void Publish(EngineUpdateResult result)
    {
        Current = result;
        Changed?.Invoke(result);
    }
}
