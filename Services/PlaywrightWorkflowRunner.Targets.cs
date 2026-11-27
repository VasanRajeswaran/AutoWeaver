using System.Diagnostics;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Self-healing target handling for the background engine:
/// <list type="bullet">
/// <item>A selector that matches several elements is used only when exactly one of them is visible (a hidden
/// duplicate, such as a collapsed mobile menu, is never a candidate). Otherwise the step stops as ambiguous.</item>
/// <item>A target that is not on the page yet is looked for by scrolling down in bounded steps, so content that
/// loads as the page scrolls appears even when the recorded scroll step was deleted.</item>
/// <item>A target outside the view (or inside a nested scroll area) is brought into view by a visible glide (Fast
/// scrolling, SmoothScroll.cs) or with mouse-wheel input in this run's rhythm (Natural scrolling); Patchright's own
/// scroll is the fallback when neither can move it.</item>
/// </list>
/// None of this repeats an action: it only decides which element is meant and makes it reachable.
/// </summary>
public sealed partial class PlaywrightWorkflowRunner
{
    /// <summary>Time spent looking for a target by scrolling is allowed on top of the step's timeout, up to this much.</summary>
    internal const int DiscoveryBudgetMs = 30000;

    /// <summary>
    /// Launch switches for the background Edge. Network: no QUIC, no unproxied WebRTC UDP, no DNS prefetch, and no
    /// local name resolution (every name goes to the VPN gateway). Edge's own account and Microsoft 365 services
    /// (implicit sign-in with the Windows account, sync, sidebar, shopping, feeds) open connections from the browser
    /// process that bypass the proxy, so they are switched off for these automation browsers only; the user's own
    /// Edge is not affected.
    /// </summary>
    internal static readonly string[] BackgroundBrowserArgs =
    [
        "--disable-quic", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--dns-prefetch-disable",
        "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
        "--no-first-run", "--disable-sync", "--disable-default-apps",
        // Chromium honours only the last --disable-features, so Patchright's own defaults are repeated here first
        // (unchanged behaviour), followed by Edge's account services: implicit sign-in with the Windows account and
        // msEdgeOSAccountInfoSubstrate (account info from substrate.office.com), which open direct connections.
        "--disable-features=" + string.Join(",",
            "AvoidUnnecessaryBeforeUnloadCheckSync", "DestroyProfileOnBrowserClose", "DialMediaRouteProvider", "GlobalMediaControls", "HttpsUpgrades",
            "LensOverlay", "MediaRouter", "PaintHolding", "ThirdPartyStoragePartitioning", "BlockOriginHeaderModificationOnRedirect",
            "AvoidCorsURLLoaderRestartOnRedirect", "Translate", "AutoDeElevate", "OptimizationHints", "NetworkTimeServiceQuerying", "AimEnabled",
            "msForceBrowserSignIn", "msEdgeUpdateLaunchServicesPreferredVersion",
            "msImplicitSignin", "msImplicitSignInNetworkRetry", "msEdgeOSAccountInfoSubstrate", "msSeamlessWebToBrowserSignIn", "msEnableWebToBrowserSignIn",
            "msQuickAuthToBrowserSignIn", "msHubAppsSignInSupport", "msCombinedSyncSignIn", "msProfileSignIn", "msEdgeSignInAccountPicker",
            "msEdgeSignInAccountPickerFRE", "msShowSignInIndicator", "msSignInWithMSAAccount", "msWAMAdminModeSignIn")
            // Experiments in test processes only (never in a normal run): extra features to switch off.
            + (TestIsolation.Active && Environment.GetEnvironmentVariable("AW_TEST_DISABLE_FEATURES") is { Length: > 0 } extra ? "," + extra : ""),
    ];
    /// <summary>The workflow's "natural mouse-wheel scrolling" choice; off means fast native scrolling.</summary>
    private bool _naturalScrolling;

    /// <summary>
    /// The one element <paramref name="locator"/> means: itself when it matches exactly one, the single visible match
    /// when it matches several, null when it matches none. Several visible matches (or several hidden ones) throw.
    /// </summary>
    private async Task<ILocator?> SingleAsync(ILocator locator, string ambiguous, CancellationToken ct)
    {
        var count = await locator.CountAsync().WaitAsync(ct);
        if (count == 0) return null;
        if (count == 1) return locator;
        var visible = locator.Filter(new() { Visible = true });
        if (await visible.CountAsync().WaitAsync(ct) != 1) throw new InvalidOperationException(ambiguous);
        Log?.Invoke($"The selector matched {count} elements; only one is visible, so that one is used.");
        return visible;
    }

    /// <summary>Scroll-to-discover state for one target lookup.</summary>
    private sealed class Discovery
    {
        public long SpentMs;
        public bool Finished, Logged;
        public int BottomChecks;
        public long NextAt;
        /// <summary>The recorded item's list scrolls in its own area (a virtualised list): that area first (0.20.5).</summary>
        public bool ListDone, ListLogged;
        public int ListBottomChecks;
    }

    /// <summary>The frame a step's frame chain points to (any origin).</summary>
    private async Task<IFrame> FrameOfAsync(IPage page, BrowserStepContext context, CancellationToken ct, int timeoutMs = 2000)
    {
        var frame = page.MainFrame;
        foreach (var selector in context.Frames)
        {
            // The element handle is released at once: discovery asks for the frame every few hundred milliseconds while a
            // target is missing, and unreleased handles stay alive in the browser until the page navigates.
            var handle = await frame.Locator(Resolve(selector)).ElementHandleAsync(new() { Timeout = timeoutMs }).WaitAsync(ct);
            try { frame = await handle.ContentFrameAsync() ?? throw new InvalidOperationException($"The frame '{selector}' has no document."); }
            finally { await handle.DisposeAsync(); }
        }
        return frame;
    }

    /// <summary>
    /// One bounded scroll-down step while a target is missing. Returns the milliseconds spent. Stops for good at the
    /// bottom of the page (after a moment for more content to load), when the wheel cannot move the page, inside
    /// frames, or when the discovery budget is used up.
    /// </summary>
    private async Task<long> DiscoverAsync(IPage page, WorkflowStep step, Discovery state, long elapsedMs, double speed, CancellationToken ct)
    {
        if (state.Finished || elapsedMs < state.NextAt) return 0;
        if (state.SpentMs >= DiscoveryBudgetMs) { state.Finished = true; return 0; }
        var clock = Stopwatch.StartNew();
        // Inside a frame, the frame's own document is scrolled (programmatically: the wheel would scroll the page).
        IFrame scope = page.MainFrame;
        if (step.Context.Frames.Count > 0)
        {
            try { scope = await FrameOfAsync(page, step.Context, ct); }
            catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException or InvalidOperationException) { state.NextAt = elapsedMs + 400; return clock.ElapsedMilliseconds; }   // the frame is not there yet
        }
        // A list that scrolls in its own area (a virtualised list renders only the rows in view): that area first, as the
        // page's scrolling never brings its rows in. Then the page.
        if (!state.ListDone && step.Hints?.Item != null && await DiscoverInListAsync(scope, step, state, elapsedMs, speed, ct))
        {
            state.SpentMs += clock.ElapsedMilliseconds;
            return clock.ElapsedMilliseconds;
        }
        const string read = "() => { const s = document.scrollingElement || document.documentElement; return [s.scrollTop, Math.max(0, s.scrollHeight - s.clientHeight), innerHeight, innerWidth]; }";
        var before = await scope.EvaluateAsync<double[]>(read).WaitAsync(ct);
        if (before[0] >= before[1] - 2)
        {
            // At the bottom: give lazy content a moment to arrive, then give up scrolling (lookup keeps polling).
            if (++state.BottomChecks >= 3) state.Finished = true;
            state.NextAt = elapsedMs + 400;
            return clock.ElapsedMilliseconds;
        }
        state.BottomChecks = 0;
        if (!state.Logged) { Log?.Invoke("Target not on the page yet: scrolling down to load more of the page (no recorded scroll step needed)."); state.Logged = true; }
        if (!_naturalScrolling || step.Context.Frames.Count > 0)
        {
            // Fast and adaptive: a glide of about a screen down (SmoothScroll.cs), then wait only as long as new content
            // keeps arriving (the page grows) or briefly when it does not, so lazy lists load without fixed long pauses.
            var glideGoal = new Dictionary<string, object?> { ["x"] = null, ["y"] = before[0] + before[2] * 0.9, ["o"] = SmoothScroll.Options(speed) };
            double movedBy;
            try
            {
                var glide = await scope.EvaluateAsync<System.Text.Json.JsonElement>("a => (" + SmoothScroll.ToPositionCall + ")(null, a)", glideGoal).WaitAsync(TimeSpan.FromMilliseconds(SmoothScroll.WaitBoundMs(speed)), ct);
                movedBy = glide.TryGetProperty("at", out var glideAt) && glideAt.GetArrayLength() > 1 ? glideAt[1].GetDouble() - before[0] : 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { await CancelGlideAsync(scope); throw; }
            catch (System.TimeoutException) { await CancelGlideAsync(scope); movedBy = (await scope.EvaluateAsync<double[]>(read).WaitAsync(ct))[0] - before[0]; }
            if (movedBy < 1) { state.Finished = true; Log?.Invoke("The page could not be scrolled further; continuing to wait for the target."); }
            // Settled when the scrollable height stops changing between two looks (about 0.2–0.5 s).
            var previous = -1d;
            for (var wait = 0; wait < 6; wait++)
            {
                await Task.Delay(wait == 0 ? 120 : 80, ct);
                var max = (await scope.EvaluateAsync<double[]>(read).WaitAsync(ct))[1];
                if (Math.Abs(max - previous) < 1) break;
                previous = max;
            }
            state.NextAt = elapsedMs;
            state.SpentMs += clock.ElapsedMilliseconds;
            return clock.ElapsedMilliseconds;
        }
        // Aim the wheel at a spot whose nearest scroll area is the page itself, not a nested scroller.
        var spot = await page.EvaluateAsync<double[]>(PageWheelSpot).WaitAsync(ct);
        var at = _mousePositions.GetValueOrDefault(page, (X: -1d, Y: -1d));
        if (Math.Abs(at.X - spot[0]) > 40 || Math.Abs(at.Y - spot[1]) > 40) await MovePointerAsync(page, step, spot[0], spot[1], speed, ct);
        // About a screen per burst. The destination is unknown, so the pace follows the distance to the page's end
        // (brisk far from it) rather than easing into each burst's stopping point.
        var goal = Math.Min(before[1], before[0] + before[2] * (0.85 + Random.Shared.NextDouble() * 0.3));
        var stalls = 0; var last = before[0];
        while (clock.ElapsedMilliseconds < 8000)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = goal - last;
            if (remaining < 3) break;
            await page.Mouse.WheelAsync(0, (float)_rhythm.WheelDelta(remaining)).WaitAsync(ct);
            await Task.Delay(_rhythm.WheelPause(speed, before[1] - last), ct);
            var now = (await page.EvaluateAsync<double[]>(read).WaitAsync(ct))[0];
            if (Math.Abs(now - last) < 1) { if (++stalls >= 3) { state.Finished = true; Log?.Invoke("The page did not scroll with the mouse wheel; continuing to wait for the target."); break; } }
            else stalls = 0;
            last = now;
        }
        // elapsedMs excludes discovery time, so the next look is due 150 ms of ordinary waiting from now.
        state.NextAt = elapsedMs + 150;
        state.SpentMs += clock.ElapsedMilliseconds;
        return clock.ElapsedMilliseconds;
    }

    /// <summary>
    /// One glide of the recorded item's list area (TargetMatch listArea), programmatic in both scrolling modes (as inside
    /// frames). False when there is no such area, or it is at its end for good.
    /// </summary>
    private async Task<bool> DiscoverInListAsync(IFrame scope, WorkflowStep step, Discovery state, long elapsedMs, double speed, CancellationToken ct)
    {
        var hints = TargetMatch.HintsJson(step);
        if (hints == null) return false;
        IJSHandle handle;
        try { handle = await scope.EvaluateHandleAsync(TargetMatch.ListAreaCall, hints).WaitAsync(ct); }
        catch (PlaywrightException) { return false; }
        try
        {
            // No list area (null): asked again next time, the list may not be rendered yet. 0.20.6: AsElement() throws
            // InvalidCastException for a handle to null, so a missing list failed the step as "could not be verified
            // (InvalidCastException)" instead of "the website changed" (fidelity 03, item no longer listed).
            if (handle as IElementHandle is not { } area) return false;
            const string read = "e => [e.scrollTop, Math.max(0, e.scrollHeight - e.clientHeight), e.clientHeight]";
            var before = await area.EvaluateAsync<double[]>(read).WaitAsync(ct);
            if (before[0] >= before[1] - 2)
            {
                // At the list's end: a moment for rows loaded on scroll, then the page's turn.
                if (++state.ListBottomChecks >= 3) { state.ListDone = true; return false; }
                state.NextAt = elapsedMs + 400;
                return true;
            }
            state.ListBottomChecks = 0;
            if (!state.ListLogged) { Log?.Invoke("Target not in the list yet: scrolling the list's own scroll area to bring more of its rows in."); state.ListLogged = true; }
            var goal = new Dictionary<string, object?> { ["x"] = null, ["y"] = before[0] + before[2] * 0.9, ["o"] = SmoothScroll.Options(speed) };
            double moved;
            try
            {
                var glide = await area.EvaluateAsync<System.Text.Json.JsonElement>("(e, a) => (" + SmoothScroll.ToPositionCall + ")(e, a)", goal).WaitAsync(TimeSpan.FromMilliseconds(SmoothScroll.WaitBoundMs(speed)), ct);
                moved = glide.TryGetProperty("at", out var at) && at.GetArrayLength() > 1 ? at[1].GetDouble() - before[0] : 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { await CancelGlideAsync(scope); throw; }
            catch (System.TimeoutException) { await CancelGlideAsync(scope); moved = (await area.EvaluateAsync<double[]>(read).WaitAsync(ct))[0] - before[0]; }
            if (moved < 1) { state.ListDone = true; Log?.Invoke("The list's scroll area could not be scrolled; looking further down the page instead."); return false; }
            // Settled when the list's scrollable height stops changing (rows rendered for the new position).
            var previous = -1d;
            for (var wait = 0; wait < 6; wait++)
            {
                await Task.Delay(wait == 0 ? 120 : 80, ct);
                var max = (await area.EvaluateAsync<double[]>(read).WaitAsync(ct))[1];
                if (Math.Abs(max - previous) < 1) break;
                previous = max;
            }
            state.NextAt = elapsedMs;
            return true;
        }
        catch (PlaywrightException) { return false; }   // the list re-rendered under us: the next look starts again
        finally { await handle.DisposeAsync(); }
    }

    // A point in the middle of the viewport whose nearest scrollable ancestor is the document.
    private const string PageWheelSpot = """
() => {
  const scrolls = el => { const s = getComputedStyle(el); return (/(auto|scroll|overlay)/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 1) || (/(auto|scroll|overlay)/.test(s.overflowX) && el.scrollWidth > el.clientWidth + 1); };
  const owner = el => { for (let p = el; p && p !== document.body && p !== document.documentElement; p = p.parentElement || p.getRootNode?.().host) if (scrolls(p)) return p; return null; };
  let first = null;
  for (let i = 0; i < 12; i++) {
    const x = innerWidth * (0.3 + Math.random() * 0.4), y = innerHeight * (0.3 + Math.random() * 0.4);
    first ??= [x, y];
    const hit = document.elementFromPoint(x, y);
    if (!hit || !owner(hit)) return [x, y];
  }
  return first;
}
""";

    // For the element: where to put the pointer and how far to wheel the outermost scroll area that still hides it.
    // Returns null when the element is in view. [pointerX, pointerY, dx, dy, scrollLeft, scrollTop, which scroll area (0 = outermost)]
    private const string WheelPlan = """
e => {
  const r0 = e.getBoundingClientRect();
  if (!r0.width || !r0.height) return null;
  const scrolls = el => { const s = getComputedStyle(el); return (/(auto|scroll|overlay)/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 1) || (/(auto|scroll|overlay)/.test(s.overflowX) && el.scrollWidth > el.clientWidth + 1); };
  const owner = el => { for (let p = el; p && p !== document.body && p !== document.documentElement; p = p.parentElement || p.getRootNode?.().host) if (scrolls(p)) return p; return null; };
  const chain = [];
  for (let p = e.parentElement || e.getRootNode?.().host; p && p !== document.body && p !== document.documentElement; p = p.parentElement || p.getRootNode?.().host) if (scrolls(p)) chain.push(p);
  chain.push(null);
  chain.reverse();
  for (let depth = 0; depth < chain.length; depth++) {
    const c = chain[depth];
    const r = e.getBoundingClientRect();
    const b = c ? c.getBoundingClientRect() : { left: 0, top: 0, right: innerWidth, bottom: innerHeight };
    const left = Math.max(1, b.left), right = Math.min(innerWidth - 1, b.right), top = Math.max(1, b.top), bottom = Math.min(innerHeight - 1, b.bottom);
    if (right <= left || bottom <= top) continue;
    const vw = Math.min(r.right, right) - Math.max(r.left, left), vh = Math.min(r.bottom, bottom) - Math.max(r.top, top);
    const dx = vw < Math.min(8, r.width) ? (r.left + r.right - left - right) / 2 : 0;
    const dy = vh < Math.min(8, r.height) ? (r.top + r.bottom - top - bottom) / 2 : 0;
    if (!dx && !dy) continue;
    const s = c || document.scrollingElement || document.documentElement;
    const tx = Math.max(0, Math.min(s.scrollWidth - s.clientWidth, s.scrollLeft + dx)) - s.scrollLeft;
    const ty = Math.max(0, Math.min(s.scrollHeight - s.clientHeight, s.scrollTop + dy)) - s.scrollTop;
    if (Math.abs(tx) <= 3 && Math.abs(ty) <= 3) continue;
    let spot = null;
    for (let i = 0; i < 12; i++) {
      const x = left + (right - left) * (0.3 + Math.random() * 0.4), y = top + (bottom - top) * (0.3 + Math.random() * 0.4);
      spot ??= [x, y];
      const hit = document.elementFromPoint(x, y);
      if (hit && owner(hit) === c) { spot = [x, y]; break; }
    }
    return [spot[0], spot[1], tx, ty, s.scrollLeft, s.scrollTop, depth];
  }
  return null;
}
""";

    /// <summary>
    /// Brings the target into view with wheel input in this run's rhythm: the page first, then any nested scroll
    /// area around the target. Falls back to Patchright's scroll when the wheel makes no progress or in frames.
    /// </summary>
    private async Task BringIntoViewAsync(IPage page, ILocator target, WorkflowStep step, double speed, CancellationToken ct)
    {
        // Fast scrolling (the default): a visible glide of every scroll area around the target (SmoothScroll.cs).
        if (!_naturalScrolling)
        {
            // Inside frames: each frame element glides into view in its parent page first (outermost first), then the
            // target's own scroll areas inside the frame glide, as in the Studio.
            if (step.Context.Frames.Count > 0) await GlideFramesIntoViewAsync(page, step, speed, ct);
            await GlideIntoViewAsync(target, speed, ct);
        }
        else if (step.Context.Frames.Count == 0)
        {
            var clock = Stopwatch.StartNew();
            var stalls = 0; double[]? last = null; var logged = false;
            double aimedAt = -1;   // which scroll area the pointer was put over
            while (clock.ElapsedMilliseconds < Math.Clamp(step.TimeoutMs, 5000, 20000))
            {
                ct.ThrowIfCancellationRequested();
                var plan = await target.EvaluateAsync<double[]?>(WheelPlan).WaitAsync(ct);
                if (plan == null) break;
                if (!logged) { Log?.Invoke("Automatic scroll: bringing the target into view with mouse-wheel input."); logged = true; }
                if (last != null && last[6] == plan[6] && Math.Abs(last[4] - plan[4]) < 1 && Math.Abs(last[5] - plan[5]) < 1) { if (++stalls >= 3) break; }
                else stalls = 0;
                last = plan;
                // Over the scroll area being moved; again if the wheel did nothing (something else was under the pointer).
                if (aimedAt != plan[6] || stalls > 0)
                {
                    await MovePointerAsync(page, step, plan[0], plan[1], speed, ct);
                    aimedAt = plan[6];
                }
                await page.Mouse.WheelAsync((float)_rhythm.WheelDelta(plan[2]), (float)_rhythm.WheelDelta(plan[3])).WaitAsync(ct);
                await Task.Delay(_rhythm.WheelPause(speed, Math.Max(Math.Abs(plan[2]), Math.Abs(plan[3]))), ct);
            }
        }
        // Completes anything the glide or the wheel could not (the page around a frame, scroll-locked areas); no-op when
        // already in view.
        await target.ScrollIntoViewIfNeededAsync(new() { Timeout = step.TimeoutMs }).WaitAsync(ct);
    }

    /// <summary>
    /// Glides the target's scroll areas until it sits well in view (eased, distance-based, re-measured every frame,
    /// settled before returning). Nothing moves when it is already well placed. The person scrolling ends the glide; the
    /// run waits until they are idle and measures again from there. False: the page resisted or the glide timed out.
    /// </summary>
    private async Task<bool> GlideIntoViewAsync(ILocator target, double speed, CancellationToken ct)
    {
        var logged = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            System.Text.Json.JsonElement result;
            try { result = await target.EvaluateAsync<System.Text.Json.JsonElement>(SmoothScroll.IntoViewCall, SmoothScroll.Options(speed)).WaitAsync(TimeSpan.FromMilliseconds(SmoothScroll.WaitBoundMs(speed)), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { await CancelGlideAsync(target); throw; }
            catch (System.TimeoutException) { await CancelGlideAsync(target); return false; }
            if (!SmoothScroll.Needed(result)) return true;
            if (!logged) { Log?.Invoke($"Automatic scroll: bringing the target into view ({SmoothScroll.Describe(SmoothScroll.Number(result, "distance"), SmoothScroll.Number(result, "ms"))})."); logged = true; }
            switch (SmoothScroll.Status(result))
            {
                case "interrupted": await YieldToPersonAsync(target, ct); continue;
                case "done": continue;   // measured again: nothing moves when it now sits well in view
                case "resisted" or "timeout": return false;
                default: continue;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------------ element identity (0.20.4)

    /// <summary>The item= selector part as native Patchright CSS (TargetMatch.ItemCss): the containers with that text, then the control.</summary>
    private static ILocator ItemLocator(IPage page, IFrameLocator? frame, ILocator? current, (string Container, string Target) item)
    {
        var container = current != null ? current.Locator(item.Container) : frame != null ? frame.Locator(item.Container) : page.Locator(item.Container);
        return item.Target.Length > 0 ? container.Locator(item.Target) : container;
    }

    private sealed record MatchResult(string Status, string Selector, IReadOnlyList<string> Reasons);

    /// <summary>The shared matcher (TargetMatch.cs), evaluated in the step's frame.</summary>
    private async Task<MatchResult> MatchAsync(IPage page, WorkflowStep step, string hints, CancellationToken ct)
    {
        IFrame frame;
        try { frame = await FrameOfAsync(page, step.Context, ct); }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException or InvalidOperationException) { return new("none", "", ["the frame is not there yet"]); }
        // With the recorder's accessibility library, so role and name are computed as when the step was recorded.
        var result = await frame.EvaluateAsync<System.Text.Json.JsonElement>(TargetMatch.InstalledMatch, hints).WaitAsync(ct);
        string Text(string name) => result.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
        var reasons = result.TryGetProperty("reasons", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>();
        return new(Text("status"), Text("selector"), reasons);
    }

    /// <summary>
    /// Target lookup for a step with recorded hints (both engines decide alike; the Studio's is BrowserAutomation.Targets.cs):
    /// the saved selector and its alternatives first, a positional selector only when its element does not contradict the
    /// hints, then the multi-signal matcher when they find nothing (after a short wait and scrolling to load more of the
    /// page) or several elements. A clear unique winner is used and logged with its reasons; a tie or a weak match is
    /// ambiguous (website changed), never a guess.
    /// </summary>
    private async Task<ILocator> FindByIdentityAsync(IPage page, WorkflowStep step, CancellationToken ct, double speed)
    {
        var hints = TargetMatch.HintsJson(step)!;
        if (step.Question != null) Log?.Invoke("Target question: applying the user-defined question rule; ignored wording is redacted. Target identity and ambiguity checks remain required.");
        var primarySelector = step.Selector.Length > 0 ? Resolve(step.Selector) : "";
        // An item= selector that still names a position (0.20.5 alike rows without stable names) is checked like a
        // positional selector (0.20.6), as in the Studio (recorder.js findTarget).
        var positional = step.Hints?.Positional == true || TargetMatch.PositionalItem(primarySelector)
            || step.Question != null || QuestionMatching.Recorded(step).Text.Length > 0;
        var primary = primarySelector.Length > 0 ? Locator(page, step.Context, primarySelector) : null;
        var alternatives = step.Candidates.Select(Resolve).Distinct().Where(s => s != primarySelector).Select(s => Locator(page, step.Context, s)).ToArray();
        var watch = Stopwatch.StartNew();
        var discovery = new Discovery { NextAt = Math.Clamp(step.TimeoutMs / 4, 750, 2500) };
        var scoreAfter = discovery.NextAt;
        long excluded = 0;
        MatchResult? last = null;
        string? contradiction = null;
        var scoredAt = long.MinValue / 2;
        while (watch.ElapsedMilliseconds - excluded < step.TimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var ambiguous = false;
            ILocator? hiddenPrimary = null;
            if (primary != null)
            {
                ILocator? match = null;
                try { match = await SingleAsync(primary, "The target is ambiguous; narrow its selector or frame context.", ct); }
                catch (InvalidOperationException) { ambiguous = true; }
                if (match != null && positional && await match.EvaluateAsync<string?>(TargetMatch.ContradictsCall, hints).WaitAsync(ct) is { } against)
                {
                    contradiction = against;
                    match = null;
                }
                if (match != null && step.Question == null)
                {
                    // A hidden recorded element (a responsive layout showing its twin at this size) gives way to a recorded
                    // alternative that names one visible element; otherwise it is used (it may still appear).
                    if (alternatives.Length == 0 || await match.IsVisibleAsync()) return match;
                    hiddenPrimary = match;
                }
            }
            ILocator? fallback = null;
            try
            {
                foreach (var candidate in alternatives)
                {
                    var locator = await SingleAsync(candidate, "A fallback target is ambiguous; narrow its selector or frame context.", ct);
                    if (locator == null) continue;
                    if (await locator.EvaluateAsync<string?>(TargetMatch.ContradictsCall, hints).WaitAsync(ct) is { } mismatch)
                    { contradiction = mismatch; continue; }
                    if (fallback != null)
                    {
                        var first = await fallback.ElementHandleAsync();
                        if (first == null) throw new InvalidOperationException("Fallback target detached while verifying identity.");
                        try
                        {
                            if (!await locator.EvaluateAsync<bool>("(element, first) => element === first", first))
                                throw new InvalidOperationException("Fallback candidates identify different elements.");
                        }
                        finally { await first.DisposeAsync(); }
                    }
                    else fallback = locator;
                }
            }
            catch (InvalidOperationException) { ambiguous = true; fallback = null; }
            if (fallback != null && hiddenPrimary != null && !await fallback.IsVisibleAsync()) fallback = null;
            if (fallback != null && step.Question == null) { Log?.Invoke(hiddenPrimary != null ? "The recorded target is hidden at this window size; its visible twin (a recorded alternative) was used." : "Resolved the target with recorded fallback selectors."); return fallback; }
            if (hiddenPrimary != null) return hiddenPrimary;
            var elapsed = watch.ElapsedMilliseconds - excluded;
            // The saved selectors are tried on every poll; the whole page is scored at most every ScoreIntervalMs (it reads
            // every candidate, and the page is still rendering what is being waited for). Several matches are scored at once.
            if (ambiguous || (step.Question != null || elapsed >= scoreAfter || discovery.Finished) && watch.ElapsedMilliseconds - scoredAt >= TargetMatch.ScoreIntervalMs)
            {
                scoredAt = watch.ElapsedMilliseconds;
                last = await MatchAsync(page, step, hints, ct);
                if (last.Status == "unique" && last.Selector.Length > 0 && await SingleAsync(Locator(page, step.Context, last.Selector), "The matched target is ambiguous.", ct) is { } chosen)
                {
                    Log?.Invoke($"'{step.Label}': the saved selector no longer identifies the element; the recorded hints identify one clearly: {string.Join("; ", last.Reasons)}.");
                    return chosen;
                }
                if (ambiguous) throw new InvalidOperationException("The target is ambiguous: several elements fit the recorded target" + (last.Reasons.Count > 0 ? " (" + string.Join("; ", last.Reasons) + ")" : "") + ".");
            }
            var spent = await DiscoverAsync(page, step, discovery, elapsed, speed, ct);
            excluded += spent;
            if (spent == 0) await Task.Delay(100, ct);
        }
        if (_useAiRecovery && !step.Sensitive && step.Outcome != null && step.Kind is not ("waitFor" or "waitHidden" or "waitText" or "assertText" or "extract"))
            return await RecoverWithAiAsync(page, step, ct);
        if (last?.Status == "ambiguous")
            throw new InvalidOperationException("The target is ambiguous: several elements fit the recorded target equally well (" + string.Join("; ", last.Reasons) + ").");
        if (contradiction != null)
            throw new System.TimeoutException($"Target unavailable: the recorded position now holds a different element ({contradiction}), and nothing else matches what was recorded.");
        throw new System.TimeoutException("Target unavailable: no saved way to find it matched the page" + (last?.Reasons.Count > 0 ? " (" + string.Join("; ", last.Reasons) + ")" : "") + ".");
    }

    private async Task GlideFramesIntoViewAsync(IPage page, WorkflowStep step, double speed, CancellationToken ct)
    {
        IFrameLocator? parent = null;
        foreach (var selector in step.Context.Frames.Select(Resolve))
        {
            var element = parent == null ? page.Locator(selector) : parent.Locator(selector);
            try { if (await element.CountAsync().WaitAsync(ct) != 1) return; await GlideIntoViewAsync(element, speed, ct); }
            catch (PlaywrightException) { return; }   // the frame is going away: the browser's own scroll completes it
            parent = parent == null ? page.FrameLocator(selector) : parent.FrameLocator(selector);
        }
    }

    private async Task YieldToPersonAsync(ILocator scope, CancellationToken ct)
    {
        Log?.Invoke("You scrolled during an automatic scroll: AutoWeaver waits until you stop, then continues from where you left the page.");
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < SmoothScroll.UserWaitMaxMs)
        {
            if (await scope.EvaluateAsync<double>("_ => (" + SmoothScroll.IdleCall + ")()").WaitAsync(ct) >= SmoothScroll.UserIdleMs) return;
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Stops a glide in progress (the run stopped or gave up on it); the page stays where it is.</summary>
    private static async Task CancelGlideAsync(ILocator scope)
    {
        try { await scope.EvaluateAsync("_ => (" + SmoothScroll.CancelCall + ")()", null, new() { Timeout = 1000 }).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception) { /* the page or browser is closing: nothing moves any more */ }
    }

    private static async Task CancelGlideAsync(IFrame scope)
    {
        try { await scope.EvaluateAsync(SmoothScroll.CancelCall).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception) { /* the page or browser is closing: nothing moves any more */ }
    }
}
