using System.Text.Json;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed partial class PlaywrightWorkflowRunner
{
    /// <summary>
    /// Loads a page. 0.20.4: a load that failed on the network (the website, the gateway or the VPN could not be
    /// reached) is reported as such, with the browser's error code; it was reported as a target problem ("ambiguous,
    /// covered…"), or the run went on to look for its target on the browser's error page. Only the code is kept (never
    /// the address).
    /// </summary>
    private async Task LoadPageAsync(IPage page, string url, int timeout, CancellationToken ct)
    {
        var since = Observations.LastSeq;
        IResponse? response;
        try { response = await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout }).WaitAsync(ct); }
        catch (PlaywrightException ex) when (!ct.IsCancellationRequested)
        {
            BrowserCrashGuard.Trace("bg: page load failed " + ex.GetType().Name + ": " + ex.Message.Split('\n')[0]);
            // The browser's code from the error, or else from this load's own failed document request (observed).
            if ((NetworkError(ex) ?? await FailedDocumentAsync(since)) is { } code) throw new PageLoadFailedException(code);
            throw;
        }
        if (response == null && page.Url.StartsWith("chrome-error://", StringComparison.OrdinalIgnoreCase))
            throw new PageLoadFailedException(await FailedDocumentAsync(since) ?? "net::ERR_FAILED");
        CheckNavigation(response);
    }

    /// <summary>The network error code of a page (document) request made after <paramref name="since"/>; its failure event may arrive just after the load's error, so it is awaited briefly.</summary>
    private async Task<string?> FailedDocumentAsync(long since)
    {
        for (var wait = 0; wait < 10; wait++)
        {
            // The load's own request is the first document request after it began; frames' documents come later.
            if (Observations.Requests().FirstOrDefault(r => r.Seq > since && r.ResourceType == "document") is { } first)
            {
                if (first.Failure is { } failure) return NetworkError(new Exception(failure));
                if (first.Status != null || first.Finished != null) return null;   // it was answered: not a connection failure
            }
            await Task.Delay(50);
        }
        return null;
    }

    /// <summary>A page load failed on the network (see <see cref="LoadPageAsync"/>).</summary>
    internal sealed class PageLoadFailedException(string code) : InvalidOperationException(
        $"The page could not be loaded: the connection failed ({code}). Check the website, the network and the VPN connection. The run was stopped; no action was repeated.");

    private async Task VerifyRecordedNavigationAsync(IPage page, WorkflowStep checkpoint, WorkflowStep? anchor, int timeout, CancellationToken ct)
    {
        var expected = new Uri(Resolve(checkpoint.Url));
        // Checkpoints recorded with a navigation intent (0.16.0 on) are decided by the page's identity; older ones keep
        // their original rules below unchanged.
        var intent = checkpoint.Intent;
        var useIntent = intent is { } i && (i.Title.Length > 0 || i.Heading.Length > 0 || i.Parts.Count > 0);
        Navigation.NavigationMatch? last = null;
        try
        {
        await WaitAsync(async () =>
        {
            if (page.IsClosed) throw new InvalidOperationException("The destination page closed before verification.");
            if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var current)) return false;
            try
            {
                if (!await page.EvaluateAsync<bool>("document.readyState !== 'loading'")) return false;
                if (useIntent)
                {
                    var raw = await page.EvaluateAsync<string>(BrowserAutomation.PageIdentityScript);
                    using var doc = JsonDocument.Parse(raw);
                    var identity = new Navigation.PageIdentity(Observation.Redaction.Text(doc.RootElement[0].GetString(), 200), Observation.Redaction.Text(doc.RootElement[1].GetString(), 200));
                    last = Navigation.NavigationMatcher.Evaluate(expected, current, intent!, identity);
                    var moved = _navigationEpochs.GetValueOrDefault(page) > _navigationBaselines.GetValueOrDefault(page);
                    switch (last.Verdict)
                    {
                        case Navigation.NavigationVerdict.Exact: return true;
                        // A different address is accepted only after a page change this action caused.
                        case Navigation.NavigationVerdict.Equivalent when moved: Log?.Invoke("  Navigation verified: " + last.Explanation); return true;
                        case Navigation.NavigationVerdict.Different when moved:
                            throw new Navigation.NavigationMismatchException("Navigation stopped: " + last.Explanation + " No action was taken on that page.");
                        default: return false;
                    }
                }
                if (current.AbsoluteUri == expected.AbsoluteUri) return true;
                // No next action to look for: the recorded website and page path after an observed page change (only the
                // query may differ, as with search results and one-time tokens).
                if ((anchor == null || anchor.Kind is "navigate" or "waitUrl") && _navigationEpochs.GetValueOrDefault(page) > _navigationBaselines.GetValueOrDefault(page)
                    && current.GetLeftPart(UriPartial.Authority) == expected.GetLeftPart(UriPartial.Authority)
                    && current.AbsolutePath.TrimEnd('/') == expected.AbsolutePath.TrimEnd('/')) return true;
                if (_navigationEpochs.GetValueOrDefault(page) <= _navigationBaselines.GetValueOrDefault(page)
                    || current.GetLeftPart(UriPartial.Authority) != expected.GetLeftPart(UriPartial.Authority)
                    || anchor == null || anchor.Context.Page != checkpoint.Context.Page || anchor.Kind is "navigate" or "waitUrl") return false;
                if (anchor.Url.Length > 0 && new Uri(Resolve(anchor.Url)).GetLeftPart(UriPartial.Authority) != current.GetLeftPart(UriPartial.Authority)) return false;
                // Fresh one-time URL: require the recorded site's next rendered target, including below the fold.
                var selectors = new[] { anchor.Selector }.Concat(anchor.Candidates).Where(s => s.Length > 0).Select(Resolve).Distinct();
                IElementHandle? chosen = null;
                try
                {
                    foreach (var selector in selectors)
                    {
                        var locator = Locator(page, anchor.Context, selector);
                        var count = await locator.CountAsync();
                        if (count > 1) throw new InvalidOperationException("The navigation destination target is ambiguous.");
                        if (count == 0 || !await locator.IsVisibleAsync()) continue;
                        if (chosen != null && !await locator.EvaluateAsync<bool>("(e, other) => e === other", chosen))
                            throw new InvalidOperationException("Navigation destination candidates disagree.");
                        chosen ??= await locator.ElementHandleAsync();
                    }
                    return chosen != null;
                }
                finally { if (chosen != null) await chosen.DisposeAsync(); }
            }
            catch (PlaywrightException) when (!page.IsClosed) { return false; } // A redirect can replace the execution context while observing it.
        }, timeout, ct);
        }
        catch (System.TimeoutException) when (useIntent)
        {
            throw new System.TimeoutException("Navigation checkpoint failed: " + (last?.Explanation ?? "the page did not finish loading.") + " No action was repeated.");
        }
    }

    private async Task<object> ObserveFailureAsync(IPage page, WorkflowStep step)
    {
        // No field values, text, URLs, cookies, selectors or screenshots are collected here.
        try
        {
            var state = await page.EvaluateAsync<JsonElement>("""
                ({readyState:document.readyState,visibility:document.visibilityState,focused:document.hasFocus(),
                  viewport:[innerWidth,innerHeight],screen:[screen.width,screen.height],dpr:devicePixelRatio})
                """).WaitAsync(TimeSpan.FromSeconds(2));
            object? target = null;
            if (_resolvedTargets.TryGetValue(step.Id, out var locator))
            {
                var count = await locator.CountAsync().WaitAsync(TimeSpan.FromSeconds(1));
                target = new { count };
                if (count == 1)
                    target = await locator.EvaluateAsync<JsonElement>("""
                        e => ({count:1,tag:e.tagName,type:e.getAttribute('type'),disabled:!!e.disabled,readOnly:!!e.readOnly,
                          connected:e.isConnected,rendered:!!(e.getBoundingClientRect().width&&e.getBoundingClientRect().height),focused:e.matches(':focus')})
                        """).WaitAsync(TimeSpan.FromSeconds(1));
            }
            return new { pageClosed = page.IsClosed, state, target, frameCount = page.Frames.Count,
                navigationObserved = _navigationEpochs.GetValueOrDefault(page) > _navigationBaselines.GetValueOrDefault(page) };
        }
        catch { return new { observationUnavailable = true, pageClosed = page.IsClosed }; }
    }
}
