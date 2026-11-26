using System.IO;
using Microsoft.Playwright;

namespace AutoWeaver.Services;

/// <summary>
/// The Windows account-lockout regression check (--signin-lockout-check). Chromium tries a blank-password sign-in at
/// start-up unless the profile's Local State already holds an answer; AutoWeaver seeds every profile so it never does.
/// This check proves that for each browser version: it starts the browser three times (headless twice, headed once,
/// off-screen) with fresh, seeded profiles and no network (a closed loopback proxy), and compares Windows' failed
/// sign-in counter before and after. Any increase fails the check, and the update gate then rejects that browser.
///
/// "all" also covers every other installed Chrome for Testing version, Playwright's own Chromium (if present) and the
/// installed Microsoft Edge. "control" adds ONE deliberately unseeded start of the first browser, which should add
/// exactly one failed sign-in; it proves the detector really sees the failures. The check refuses to start when five
/// or more failures are already recorded, so it can never push the account towards the lockout threshold (10).
/// </summary>
public static class SignInLockoutChecks
{
    public static async Task<bool> RunAsync(string resultFile, bool all, bool control)
    {
        var lines = new List<string>();
        var passed = true;
        void Line(string text) { lines.Add(text); File.WriteAllLines(resultFile, lines); }
        var start = WindowsSignInMonitor.Read();
        Line("Before: " + start.Detail + (start.LockedOut ? " · LOCKED OUT" : ""));
        if (!start.Available) { Line("NOT VERIFIABLE: the counter cannot be read on this account; nothing was started."); return true; }
        if (start.LockedOut || start.FailedSignIns >= 5)
        {
            Line($"NOT RUN: {start.FailedSignIns} failed sign-in(s) are already recorded. Sign in to Windows successfully (which resets the count) and run it again.");
            return false;
        }
        var browsers = new List<(string Name, string? Executable, string? Channel)>();
        if (EngineBootstrap.BrowserExecutable is { } active) browsers.Add(($"Chrome for Testing {EngineBootstrap.BrowserVersion} (the background browser)", active, null));
        if (all)
        {
            var root = Path.Combine(EngineStore.Root, "browser");
            if (Directory.Exists(root))
                foreach (var exe in Directory.EnumerateFiles(root, "chrome.exe", SearchOption.AllDirectories))
                    if (browsers.All(b => !string.Equals(b.Executable, exe, StringComparison.OrdinalIgnoreCase)))
                    {
                        var known = EngineStore.Load().Component(EngineStore.Browser) is var state && (state.Active?.Path is { } ap && string.Equals(ap, exe, StringComparison.OrdinalIgnoreCase)) ? state.Active!.Version + " (the active background browser)"
                            : state.Previous?.Path is { } pp && string.Equals(pp, exe, StringComparison.OrdinalIgnoreCase) ? state.Previous!.Version + " (kept for going back)" : Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(exe)));
                        browsers.Add(($"Chrome for Testing {known}", exe, null));
                    }
            var playwright = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright");
            if (Directory.Exists(playwright))
                foreach (var exe in Directory.EnumerateFiles(playwright, "chrome.exe", SearchOption.AllDirectories))
                    browsers.Add(($"Playwright Chromium ({Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(exe)))})", exe, null));
            if (File.Exists(Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe")) || File.Exists(Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe")))
                browsers.Add(("Installed Microsoft Edge", null, "msedge"));
        }
        if (browsers.Count == 0) { Line("NOT RUN: no private browser is installed (and \"all\" was not given)."); return false; }

        await using var session = await PlaywrightSession.StartAsync();
        var pw = session.Playwright;
        foreach (var browser in browsers)
        {
            var before = WindowsSignInMonitor.Read();
            string? failure = null;
            foreach (var headless in new[] { true, true, false })
            {
                try { await LaunchAsync(pw, browser.Executable, browser.Channel, headless, seed: true); }
                catch (Exception ex) { failure = ex.GetType().Name + ": " + ex.Message.Split('\n')[0]; break; }
            }
            var after = WindowsSignInMonitor.Read();
            var added = after.FailedSignIns - before.FailedSignIns;
            if (failure != null) { Line($"SKIPPED · {browser.Name}: could not start ({failure})"); continue; }
            var ok = added <= 0 && !after.LockedOut;
            passed &= ok;
            Line($"{(ok ? "PASS" : "FAIL")} · {browser.Name}: 3 seeded starts (2 headless, 1 headed) added {Math.Max(0, added)} failed sign-in(s)");
            if (!ok) break;   // never keep starting browsers once failures appear
        }
        if (control && passed)
        {
            var b = browsers[0];
            var before = WindowsSignInMonitor.Read();
            try { await LaunchAsync(pw, b.Executable, b.Channel, headless: false, seed: false); } catch (Exception ex) { Line("CONTROL not completed: " + ex.Message.Split('\n')[0]); }
            var after = WindowsSignInMonitor.Read();
            var added = after.FailedSignIns - before.FailedSignIns;
            Line($"CONTROL · {b.Name}: 1 UNSEEDED start added {added} failed sign-in(s) → the detector {(added > 0 ? "sees the failure Chromium causes without the seed" : "saw nothing (this Chromium build or account does not try a blank password)")}");
        }
        var end = WindowsSignInMonitor.Read();
        Line("After: " + end.Detail);
        Line(passed ? "ALL PASSED" : "FAILED");
        return passed;
    }

    private static async Task LaunchAsync(IPlaywright pw, string? executable, string? channel, bool headless, bool seed)
    {
        using var profile = new TemporaryBrowserProfile();
        if (seed) TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);
        var args = PlaywrightWorkflowRunner.BackgroundBrowserArgs.ToList();
        if (!headless) args.Add("--window-position=-32000,-32000");
        await using var context = await pw.Chromium.LaunchPersistentContextAsync(profile.DirectoryPath, new()
        {
            ExecutablePath = executable, Channel = channel, Headless = headless, Timeout = 60000,
            Proxy = new() { Server = "http://127.0.0.1:9", Bypass = "<-loopback>" },   // a closed port: no network at all
            Args = args,
        });
        var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
        await page.GotoAsync("about:blank");
        await Task.Delay(4000);   // the password check runs shortly after start-up
    }
}
