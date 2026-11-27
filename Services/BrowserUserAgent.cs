using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace AutoWeaver.Services;

/// <summary>One policy for runtime/default and saved-profile identities, applied before navigation.</summary>
internal static class BrowserUserAgent
{
    internal static string Normalize(string value)
    {
        var result = Regex.Replace(value, "HeadlessChrome/", "Chrome/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (result.Contains("headless", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The saved user-agent contains an unsupported headless identifier. Choose a standard browser profile before running.");
        return result;
    }

    internal static void Prepare(BrowserTypeLaunchPersistentContextOptions options)
    {
        if (!string.IsNullOrEmpty(options.UserAgent))
        {
            options.UserAgent = Normalize(options.UserAgent);
            return;
        }
        // Resolve the version before starting the browser, so its very first request uses this identity.
        var executable = options.ExecutablePath;
        var edge = options.Channel == "msedge";
        if (string.IsNullOrEmpty(executable) && edge)
        {
            executable = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
                .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Microsoft", "Edge", "Application", "msedge.exe"))
                .FirstOrDefault(File.Exists);
            if (executable != null) { options.ExecutablePath = executable; options.Channel = null; }
        }
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
            throw new InvalidDataException("The browser executable could not be found to determine its standard user-agent. No browser was started.");
        var version = FileVersionInfo.GetVersionInfo(executable).FileMajorPart;
        if (version < 100) throw new InvalidDataException("The browser version could not be verified for its standard user-agent. No browser was started.");
        options.UserAgent = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{version}.0.0.0 Safari/537.36"
            + (edge ? $" Edg/{version}.0.0.0" : "");
    }
}
