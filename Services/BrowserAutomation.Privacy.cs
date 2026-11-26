using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    /// <summary>Manual clear, unavailable while recording or replaying.</summary>
    public async Task ClearStoredBrowserDataAsync()
    {
        EnsureInitialized();
        if (IsRecording || IsRunning) throw new InvalidOperationException("Stop recording or replay before clearing browsing data.");
        await ClearBrowserDataCoreAsync(CancellationToken.None);
    }

    internal async Task ClearBrowserDataForRunAsync(CancellationToken token)
    {
        EnsureInitialized();
        if (!IsRunning || !_preparingIteration || IsRecording)
            throw new InvalidOperationException("Run data can only be cleared during workflow preparation.");
        await ClearBrowserDataCoreAsync(token);
    }

    private async Task ClearBrowserDataCoreAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var core = _browser.LiveCore();
        core.Stop();
        // Unload the website so its scripts cannot immediately repopulate the cleared storage.
        _emptying = true;
        try { await NavigateOperationAsync(() => core.Navigate("about:blank"), token); }
        finally { _emptying = false; }
        PageIsAppBlank = true;   // the page was closed by AutoWeaver: nothing the user opened is left
        await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite
            | CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.BrowsingHistory
            | CoreWebView2BrowsingDataKinds.DownloadHistory | CoreWebView2BrowsingDataKinds.GeneralAutofill
            | CoreWebView2BrowsingDataKinds.PasswordAutosave);
        await CdpAsync("Page.resetNavigationHistory", new { }, CancellationToken.None);
        token.ThrowIfCancellationRequested();
        Log?.Invoke("Stored browser data cleared and the page closed. Saved workflows, variables, API endpoints and VPN settings are kept.");
    }
}
