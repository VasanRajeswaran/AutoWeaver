using System.Diagnostics;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private async Task WaitForRecordedNavigationAsync(string recordedUrl, int timeout, CancellationToken token, NavigationIntent? intent = null)
    {
        var expected = ValidateUrl(ResolveVariables(recordedUrl));
        var timer = Stopwatch.StartNew();
        Services.Navigation.NavigationMatch? last = null;
        // Checkpoints recorded with a navigation intent (0.16.0 on) are decided by the page's identity; older ones keep
        // their original rules below unchanged.
        var useIntent = intent is { } i && (i.Title.Length > 0 || i.Heading.Length > 0 || i.Parts.Count > 0);
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop(); await WaitWhilePausedAsync(token); timer.Start();
            token.ThrowIfCancellationRequested();
            if (useIntent && !_navigating && Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var here)
                && await ExecuteScriptAsync("document.readyState !== 'loading'") == "true")
            {
                var identity = await ReadPageIdentityAsync();
                last = Services.Navigation.NavigationMatcher.Evaluate(expected, here, intent!, identity);
                switch (last.Verdict)
                {
                    case Services.Navigation.NavigationVerdict.Exact: return;
                    // A different address is accepted only after a page change this action caused.
                    case Services.Navigation.NavigationVerdict.Equivalent when _navigationEpoch > _actionNavigationBaseline:
                        Log?.Invoke("Navigation verified: " + last.Explanation);
                        return;
                    case Services.Navigation.NavigationVerdict.Different when _navigationEpoch > _actionNavigationBaseline:
                        throw new Services.Navigation.NavigationMismatchException("Navigation stopped: " + last.Explanation + " No action was taken on that page.");
                }
                await Task.Delay(100, token);
                continue;
            }
            if (!useIntent && !_navigating && await ExecuteScriptAsync("!!window.__autoweaver && document.readyState !== 'loading'") == "true")
            {
                // Never navigate to an expired recorded token. A changed URL is accepted only
                // after an observed transition, on the recorded destination origin, with a
                // rendered target from the next actionable step. It may need recorded scrolling
                // before it enters the viewport. Explicit Wait URL actions remain exact.
                var byAddress = CheckpointByAddress(expected, _checkpointAnchor);
                if (byAddress == true) return;
                if (byAddress == false)
                {
                    var anchor = _checkpointAnchor!;
                    var primary = ResolveVariables(anchor.Selector);
                    var candidates = anchor.Candidates.Select(ResolveVariables).Distinct(StringComparer.Ordinal).ToArray();
                    var choice = JsonSerializer.Deserialize<TargetChoice>(await ExecuteScriptAsync(
                        $"window.__autoweaver?.chooseSelector({Js(primary)}, {Js(candidates)}) ?? null"), Json);
                    var target = choice is { Count: 1, Error.Length: 0, Selector.Length: > 0 }
                        ? JsonSerializer.Deserialize<OutcomeObservation>(await ExecuteScriptAsync(
                            $"window.__autoweaver?.verify({Js(choice.Selector)}, 'destination', '') ?? null"), Json) : null;
                    if (target is { Count: 1, Matches: true })
                    {
                        Log?.Invoke("Verified the fresh destination using its recorded website and next action's rendered target. Recorded scrolling will run next.");
                        return;
                    }
                }
            }
            await Task.Delay(50, token);
        }
        var misplaced = _replayWorkflow is { } wf ? WorkflowLogic.MisplacedNavigationWaits(wf.Steps).FirstOrDefault(m => wf.Steps[m.StepIndex].Url == recordedUrl) : null;
        if (useIntent)
            throw new DestinationUnverifiedException("Navigation checkpoint failed: " + (last?.Explanation ?? "the page did not finish loading.") + " No action was repeated."
                + (misplaced != null ? " Likely cause: " + misplaced.Message : ""));
        throw new DestinationUnverifiedException("Navigation checkpoint failed: neither the recorded URL nor a fresh destination on the recorded website with the next actionable target was verified. No action was repeated."
            + (misplaced != null ? " Likely cause: " + misplaced.Message : ""));
    }

    /// <summary>The open page and what it shows, for the step editor's "Test against the open page". Never starts a browser.</summary>
    public async Task<(string Url, Services.Navigation.PageIdentity Identity)?> OpenPageIdentityAsync()
    {
        if (!IsStarted || !Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return null;
        return (CurrentUrl, await ReadPageIdentityAsync());
    }

    /// <summary>The current page's title and main heading (the first h1), bounded and redacted.</summary>
    private async Task<Services.Navigation.PageIdentity> ReadPageIdentityAsync()
    {
        try
        {
            using var outer = JsonDocument.Parse(await ExecuteScriptAsync(PageIdentityScript));
            var json = outer.RootElement.ValueKind == JsonValueKind.String ? outer.RootElement.GetString()! : outer.RootElement.GetRawText();
            using var doc = JsonDocument.Parse(json);
            return new(Services.Observation.Redaction.Text(doc.RootElement[0].GetString(), 200), Services.Observation.Redaction.Text(doc.RootElement[1].GetString(), 200));
        }
        catch (Exception) { return new("", ""); }
    }

    /// <summary>The page's title and main heading as a JSON array string (shared by both engines).</summary>
    internal const string PageIdentityScript = "JSON.stringify([String(document.title || '').slice(0, 300), String((document.querySelector('h1, [role=\"heading\"][aria-level=\"1\"]') || {}).innerText || '').trim().slice(0, 300)])";

    /// <summary>Recording: reads what a recorded page change reached (its heading may render shortly after the change).</summary>
    private async Task CaptureNavigationIntentAsync(WorkflowStep checkpoint, string linkText)
    {
        try
        {
            var url = checkpoint.Url;
            Services.Navigation.PageIdentity identity = new("", "");
            for (var attempt = 0; attempt < 10 && CurrentUrl == url; attempt++)
            {
                identity = await ReadPageIdentityAsync();
                if (identity.Heading.Length > 0) break;
                await Task.Delay(200);
            }
            if (CurrentUrl != url || identity.Title.Length == 0 && identity.Heading.Length == 0) return;
            checkpoint.Intent = new NavigationIntent { Title = identity.Title, Heading = identity.Heading, LinkText = Services.Observation.Redaction.Text(linkText, 200) };
        }
        catch (Exception) { /* the checkpoint keeps the original matching rules */ }
    }

    /// <summary>
    /// The part of a recorded page change that needs no page access. True: the recorded address is open.
    /// False: a page change was observed on the recorded website, so the next action's element decides.
    /// Null: this page cannot be the recorded destination. Shared by replay and the repair watcher.
    /// </summary>
    private bool? CheckpointByAddress(Uri expected, WorkflowStep? anchor)
    {
        if (UrlsEqual(CurrentUrl, expected.AbsoluteUri)) return true;
        // No next action to look for (the checkpoint ends the workflow, or a navigation follows it): a page change seen
        // after the action, on the recorded website AND the recorded page path, is the destination. Only the query may
        // differ (search pages and sign-in redirects add one-time values such as &ei= or &session=).
        if ((anchor == null || anchor.Kind is "navigate" or "waitUrl") && _navigationEpoch > _actionNavigationBaseline
            && Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var arrived)
            && arrived.GetLeftPart(UriPartial.Authority).Equals(expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            && string.Equals(arrived.AbsolutePath.TrimEnd('/'), expected.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
            return true;
        if (_navigationEpoch > _actionNavigationBaseline
            && Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var current)
            && current.GetLeftPart(UriPartial.Authority).Equals(expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            && anchor is { Selector.Length: > 0 } && anchor.Kind is not ("navigate" or "waitUrl")
            && (string.IsNullOrEmpty(anchor.Url) || SameOrigin(ResolveVariables(anchor.Url), current)))
            return false;
        return null;
    }

    private static bool SameOrigin(string url, Uri current) => Uri.TryCreate(url, UriKind.Absolute, out var expected)
        && expected.GetLeftPart(UriPartial.Authority).Equals(current.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
}
