using System.IO;
using System.Security.Cryptography;
using System.Text;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static class BundledProfiles
{
    public static void Import(string directory, BrowserSettings settings, BrowserSettingsStore settingsStore, VpnProfileStore vpnStore)
    {
        if (!Directory.Exists(directory)) return;
        if (File.Exists(Path.Combine(directory, "desktop-current.policy")))
        {
            // Keep explicit version-matching opt-outs when this existing policy rebuilds the catalogue.
            var optedOut = settings.Profiles.Where(p => p.AutoUpdateVersion == false &&
                UserAgentVersions.ShouldUpdate(new UserAgentProfile { Id = p.Id, UserAgent = p.UserAgent }))
                .Select(p => UserAgentVersions.Resolve(new UserAgentProfile { UserAgent = p.UserAgent, AutoUpdateVersion = true }, settings.RuntimeDefaultUserAgent))
                .ToHashSet(StringComparer.Ordinal);
            settings.Profiles = UserAgentCatalog.Build(settings.RuntimeDefaultUserAgent).Select(a => new UserAgentProfile { Id = a.Id, Name = a.Name, UserAgent = a.UserAgent, AutoUpdateVersion = !optedOut.Contains(a.UserAgent) }).ToList();
            settings.Profiles.Insert(0, new UserAgentProfile { Id = BrowserSettingsStore.DefaultProfileId, Name = "Edge · runtime default", UserAgent = "" });
            if (!settings.Profiles.Any(p => p.Id == settings.SelectedProfileId)) settings.SelectedProfileId = BrowserSettingsStore.DefaultProfileId;
            settingsStore.Save(settings);
        }
        var uaFile = Path.Combine(directory, "user-agents.txt");
        var agents = File.Exists(uaFile) ? File.ReadAllLines(uaFile).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray() : [];
        foreach (var agent in agents) BrowserSettingsStore.ValidateUserAgent(agent);
        var files = Directory.GetFiles(directory, "*.conf", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var configs = files.Select(path => (Path: path, Config: WireGuardConfiguration.Parse(File.ReadAllText(path)))).ToArray();
        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var fingerprint = Hash(string.Join("\n", agents) + string.Join("\n", configs.Select(x => Hash(x.Config.CanonicalText))));
        var receipt = Path.Combine(Path.GetDirectoryName(settingsStore.FilePath)!, "profile-bundle-" + fingerprint + ".imported");
        if (File.Exists(receipt)) return;
        var knownAgents = settings.Profiles.Select(x => x.UserAgent).ToHashSet(StringComparer.Ordinal);
        var names = settings.Profiles.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in File.Exists(Path.Combine(directory, "desktop-current.policy")) ? Array.Empty<string>() : agents)
        {
            if (!knownAgents.Add(agent)) continue;
            var name = "Imported UA " + Hash(agent)[..12];
            while (!names.Add(name)) name += "x";
            settings.Profiles.Add(new UserAgentProfile { Name = name, UserAgent = agent });
        }
        BrowserSettingsStore.Validate(settings);
        var knownConfigs = vpnStore.LoadAll().Select(x => Hash(vpnStore.ReadConfiguration(x).CanonicalText)).ToHashSet(StringComparer.Ordinal);
        foreach (var item in configs)
            if (knownConfigs.Add(Hash(item.Config.CanonicalText))) vpnStore.Import(item.Path);
        settingsStore.Save(settings);
        File.WriteAllText(receipt, "Imported successfully. Deleting profiles in the app will not reimport this unchanged bundle.");
    }
}
