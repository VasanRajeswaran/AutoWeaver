using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Checks real website scripts under tracking protection using only an isolated local origin.</summary>
public static class PrivacyIntegrationChecks
{
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("PRIVACY CHECK: " + message);
        }

        var originalLevel = engine.TrackingProtectionLevel;
        var fixtureId = Guid.NewGuid().ToString("N");
        var host = "privacy-" + fixtureId + ".autoweaver.local";
        // A different subdomain of autoweaver.local would still be same-site and would not test
        // third-party-cookie enforcement. This host has a different registrable domain.
        var thirdPartyHost = "privacy-fixture-" + fixtureId + ".test";
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var directory = Path.GetFullPath(Path.Combine(temporaryRoot, "AutoWeaver-privacy-" + fixtureId));
        var core = browser.CoreWebView2;
        var relativeProfile = Path.GetRelativePath(temporaryRoot, Path.GetFullPath(core.Profile.ProfilePath));
        var profileRootName = relativeProfile.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        const string isolatedProfilePrefix = "AutoWeaver-browser-check-";
        Check(!Path.IsPathRooted(relativeProfile) && profileRootName.StartsWith(isolatedProfilePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(profileRootName[isolatedProfilePrefix.Length..], "N", out _),
            "Storage-clearing checks may run only in an isolated temporary self-test browser profile.");
        Directory.CreateDirectory(directory);
        var mapped = false;
        var thirdPartyMapped = false;

        async Task WaitForAsync(string expression, string failure)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (await engine.ExecuteScriptAsync(expression) == "true") return;
                await Task.Delay(40);
            }
            throw new InvalidOperationException("PRIVACY CHECK: " + failure);
        }

        async Task WaitForPageScriptsAsync()
        {
            await WaitForAsync("""
                    Boolean(window.inlineScriptRan && window.externalScriptRan && window.workerReply === 'worker:ready'
                        && document.querySelector('#child').contentWindow.frameScriptRan)
                    """, "Normal inline, external, iframe or worker scripts did not run.");
        }

        async Task AssertChangesRejectedAsync(string context)
        {
            var before = engine.TrackingProtectionLevel;
            var beforeUrl = engine.CurrentUrl;
            var rejected = false;
            try { engine.ApplyTrackingProtection(before == "strict" ? "balanced" : "strict"); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && engine.TrackingProtectionLevel == before && engine.IsJavaScriptEnabled,
                "Changing tracking protection during " + context + " must be rejected without changing script access.");
            rejected = false;
            try { await engine.ClearStoredBrowserDataAsync(); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && engine.CurrentUrl == beforeUrl && engine.IsJavaScriptEnabled,
                "Clearing browsing data during " + context + " must be rejected without closing the page.");
        }

        try
        {
            // ExecuteScriptAsync remains usable even when page JavaScript is disabled. These markers
            // must therefore be created by scripts delivered with the actual page, never by the host.
            await File.WriteAllTextAsync(Path.Combine(directory, "index.html"), """
                <!doctype html><html><head><meta charset="utf-8"><title>Local privacy check</title></head>
                <body><form id="form"><label>Name <input id="name" name="name"></label>
                <button id="submit" type="submit">Submit</button></form><output id="result"></output>
                <iframe id="child" src="frame.html" title="Local child frame"></iframe>
                <script>
                    window.inlineScriptRan = true;
                    window.submitCount = 0;
                    document.querySelector('#form').addEventListener('submit', event => {
                        event.preventDefault();
                        window.submitCount++;
                        document.querySelector('#result').textContent = document.querySelector('#name').value;
                    });
                    const worker = new Worker('worker.js');
                    worker.onmessage = event => { window.workerReply = event.data; worker.terminate(); };
                    worker.postMessage('ready');
                </script>
                <script src="normal.js"></script></body></html>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory, "normal.js"), "window.externalScriptRan = true;");
            await File.WriteAllTextAsync(Path.Combine(directory, "frame.html"), "<!doctype html><title>Local frame</title><script>window.frameScriptRan = true;</script>");
            await File.WriteAllTextAsync(Path.Combine(directory, "worker.js"), "self.onmessage = event => self.postMessage('worker:' + event.data);");
            await File.WriteAllTextAsync(Path.Combine(directory, "cookies.html"), $$"""
                <!doctype html><meta charset="utf-8"><title>Local cookie check</title>
                <script>
                    window.cookiePageScriptRan = true;
                    document.cookie = 'autoweaver_firstparty=present; Path=/; Secure; SameSite=Lax';
                    addEventListener('message', event => {
                        if (event.origin === 'https://{{thirdPartyHost}}'
                            && event.source === document.querySelector('#cookie-child').contentWindow
                            && event.data?.kind === 'autoweaver-cookie-probe') window.cookieProbe = event.data;
                    });
                </script>
                <iframe id="cookie-child" src="https://{{thirdPartyHost}}/third-party.html" title="Cross-site cookie probe"></iframe>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory, "third-party.html"), $$"""
                <!doctype html><title>Cross-site script</title><script>
                    parent.postMessage({ kind: 'autoweaver-cookie-probe', scriptRan: true, cookies: document.cookie }, 'https://{{host}}');
                </script>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory, "storage-read.html"), """
                <!doctype html><title>Local storage readback</title><script>
                    window.readScriptRan = true;
                    window.savedStorageValue = localStorage.getItem('autoweaver-privacy-check');
                    window.savedSessionValue = sessionStorage.getItem('autoweaver-privacy-check');
                    window.savedCookies = document.cookie;
                    caches.keys().then(names => { window.savedCacheNames = names; window.storageReadReady = true; });
                </script>
                """);
            core.SetVirtualHostNameToFolderMapping(host, directory, CoreWebView2HostResourceAccessKind.DenyCors);
            mapped = true;
            core.SetVirtualHostNameToFolderMapping(thirdPartyHost, directory, CoreWebView2HostResourceAccessKind.DenyCors);
            thirdPartyMapped = true;
            var url = "https://" + host + "/index.html";

            engine.ApplyTrackingProtection("strict");
            Check(engine.TrackingProtectionLevel == "strict"
                && core.Profile.PreferredTrackingPreventionLevel == CoreWebView2TrackingPreventionLevel.Strict
                && core.Settings.IsScriptEnabled && engine.IsJavaScriptEnabled,
                "Strict tracking protection must be active while website JavaScript remains enabled.");
            await engine.NavigateAsync(url);
            await WaitForPageScriptsAsync();
            Check(await engine.ExecuteScriptAsync("typeof navigator.serviceWorker === 'object'") == "true",
                "Tracking protection should not remove service-worker support.");

            await engine.StartRecordingAsync();
            try { await AssertChangesRejectedAsync("recording"); }
            finally { await engine.StopRecordingAsync(); }

            var flow = new Workflow
            {
                StartUrl = url,
                Steps = new()
                {
                    new() { Kind = "fill", Selector = "#name", Value = "Scripts still work", DelayMs = 0 },
                    new() { Kind = "click", Selector = "#submit", DelayMs = 0 },
                    new() { Kind = "assertText", Selector = "#result", Value = "Scripts still work", DelayMs = 0 }
                }
            };
            await engine.ReplayAsync(flow, new() { Speed = 10, UseWindowsCursor = false }, CancellationToken.None,
                (_, _) => AssertChangesRejectedAsync("replay"));
            Check(await engine.ExecuteScriptAsync("window.submitCount") == "1",
                "The real page's form handler must run exactly once during replay.");

            // Changing the level does not itself reload the page or discard partially entered forms.
            engine.ApplyTrackingProtection("balanced");
            Check(core.Profile.PreferredTrackingPreventionLevel == CoreWebView2TrackingPreventionLevel.Balanced
                && engine.IsJavaScriptEnabled
                && JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("document.querySelector('#name').value")) == "Scripts still work",
                "Changing tracking protection lost form state or disabled website scripts.");
            await engine.ReloadAsync();
            await WaitForPageScriptsAsync();
            engine.ApplyTrackingProtection("strict");
            await engine.ReloadAsync();
            await WaitForPageScriptsAsync();

            await engine.NavigateAsync("https://" + host + "/cookies.html");
            Check(await engine.ExecuteScriptAsync("window.cookiePageScriptRan && document.cookie.includes('autoweaver_firstparty=present')") == "true",
                "The normal script and first-party cookie fixture must work before clearing data.");

            await engine.ExecuteScriptAsync("""
                localStorage.setItem('autoweaver-privacy-check', 'stored value');
                sessionStorage.setItem('autoweaver-privacy-check', 'stored value');
                caches.open('autoweaver-privacy-cache')
                    .then(cache => cache.put('/cached-result', new Response('cached value')))
                    .then(() => { window.storageSeedReady = true; });
                """);
            await WaitForAsync("window.storageSeedReady === true", "CacheStorage could not be seeded for the erase check.");
            Check(await engine.ExecuteScriptAsync("localStorage.getItem('autoweaver-privacy-check') === 'stored value'") == "true",
                "The localStorage fixture was not seeded.");
            Check(core.CanGoBack, "The erase fixture must have navigation history before it is cleared.");
            await engine.ClearStoredBrowserDataAsync();
            Check(engine.CurrentUrl == "about:blank", "Erase must unload the website before removing its stored data.");
            var historyWait = Stopwatch.StartNew();
            while ((core.CanGoBack || core.CanGoForward) && historyWait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(30);
            Check(!core.CanGoBack && !core.CanGoForward, "Erase left the previous website available in the navigation backstack.");
            Check((await core.CookieManager.GetCookiesAsync("")).Count == 0, "Erase left native browser cookies behind.");
            Check(engine.IsJavaScriptEnabled
                && core.Profile.PreferredTrackingPreventionLevel == CoreWebView2TrackingPreventionLevel.Strict,
                "Erase disabled JavaScript or discarded the configured privacy protections.");
            await engine.NavigateAsync("https://" + host + "/storage-read.html");
            await WaitForAsync("window.storageReadReady === true", "Normal website scripts did not run after erasing browser data.");
            Check(await engine.ExecuteScriptAsync("window.readScriptRan && window.savedStorageValue === null && window.savedSessionValue === null && window.savedCookies === '' && !window.savedCacheNames.includes('autoweaver-privacy-cache')") == "true",
                "Erase left localStorage, site cookies or CacheStorage readable by the website.");
        }
        finally
        {
            engine.ApplyTrackingProtection(originalLevel);
            // Leave the mapped document before removing its files, including its iframe and worker.
            try
            {
                await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
            }
            finally
            {
                if (mapped) core.ClearVirtualHostNameToFolderMapping(host);
                if (thirdPartyMapped) core.ClearVirtualHostNameToFolderMapping(thirdPartyHost);
                // This path is created above from a unique name, never supplied by a workflow/user.
                if (directory.StartsWith(Path.TrimEndingDirectorySeparator(temporaryRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
