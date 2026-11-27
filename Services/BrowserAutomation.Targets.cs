using System.Diagnostics;
using System.Text.Json;

using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Studio target identity (0.20.4): which element a step means, and drag and drop.
/// <list type="bullet">
/// <item>The saved selector and its recorded alternatives come first (recorder.js chooseSelector). A positional selector
/// whose element now contradicts the recorded hints (another item, other text) is not trusted.</item>
/// <item>When they find nothing (after a short wait, and after scrolling to load more of the page) or several elements,
/// the recorded hints are scored by the engine shared with the Background engine (TargetMatch.cs). Only a clear unique
/// winner is used, and the log says why it was chosen. A tie or a weak best match fails as a website change.</item>
/// <item>0.20.6: an item= selector that still names a position (0.20.5 alike rows in a structure without stable names) is
/// checked against the hints like a positional selector; an item inside its question (item= within) and the recorded
/// group (Hints.Group) tell the same answer text in two survey questions apart. All of it lives in the shared engine
/// (recorder.js findTarget and TargetMatch.cs), so the Background engine decides alike.</item>
/// </list>
/// </summary>
public sealed partial class BrowserAutomation
{
    /// <summary>State of the scroll-to-discover search for one target lookup (content loaded on scroll, a deleted scroll step).</summary>
    private sealed class DiscoveryState
    {
        public long SpentMs; public bool Done, Logged; public int BottomChecks;
        /// <summary>The recorded item's list scrolls in its own area (a virtualised list): that area first (0.20.5).</summary>
        public bool ListDone, ListLogged; public int ListBottomChecks;
    }

    /// <summary>
    /// One bounded scroll-down step while a target is missing. The time it takes is the caller's to exclude. A list that
    /// scrolls in its own area (a virtualised list renders only the rows in view) is scrolled first, as the page's
    /// scrolling never brings its rows in; then the page.
    /// </summary>
    private async Task DiscoverOnceAsync(DiscoveryState state, CancellationToken ct, string? hints = null)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            if (hints is { Length: > 0 } and not "null" && !state.ListDone && await DiscoverInListAsync(state, hints, ct)) return;
            var page = await ReadScrollInfoAsync("");
            var bottom = Math.Max(0, (page?.ScrollHeight ?? 0) - (page?.ClientHeight ?? 0));
            if (page == null || page.ScrollY >= bottom - 2)
            {
                // At the end: give content loaded on scroll a moment, then stop scrolling (the lookup keeps waiting).
                if (++state.BottomChecks >= 3) state.Done = true;
                await Task.Delay(400, ct);
                return;
            }
            state.BottomChecks = 0;
            if (!state.Logged) { Log?.Invoke("Target not on the page yet: scrolling down to load more of the page (no recorded scroll step needed)."); state.Logged = true; }
            var plan = new WorkflowStep { Kind = "scroll", Selector = "", X = page.ScrollX, TimeoutMs = 8000,
                Y = Math.Min(bottom, page.ScrollY + page.ClientHeight * (_naturalScrolling ? 0.85 + Random.Shared.NextDouble() * 0.3 : 0.9)) };
            // Fast: a glide of about a screen, finished once the page height has stopped changing.
            try { await ScrollAsync(plan, ct, paceToY: bottom); }
            catch (TimeoutException) { state.Done = true; Log?.Invoke("The page did not scroll with the mouse wheel; continuing to wait for the target."); }
        }
        finally
        {
            state.SpentMs += clock.ElapsedMilliseconds;
            if (state.SpentMs >= 30000) state.Done = true;
        }
    }

    /// <summary>One scroll of the recorded item's list area; false when there is none (or it is at its end for good).</summary>
    private async Task<bool> DiscoverInListAsync(DiscoveryState state, string hints, CancellationToken ct)
    {
        var list = JsonSerializer.Deserialize<string>(await ExecuteScriptAsync($"window.__autoweaver?.listScroller?.({hints}) ?? ''"), Json) ?? "";
        if (list.Length == 0) return false;   // asked again next time: the list may not be rendered yet
        var area = await ReadScrollInfoAsync(list);
        if (area is not { Count: 1 }) return false;
        var end = Math.Max(0, area.ScrollHeight - area.ClientHeight);
        if (area.ScrollY >= end - 2)
        {
            // At the list's end: a moment for rows loaded on scroll, then the page's turn.
            if (++state.ListBottomChecks >= 3) { state.ListDone = true; return false; }
            await Task.Delay(400, ct);
            return true;
        }
        state.ListBottomChecks = 0;
        if (!state.ListLogged) { Log?.Invoke("Target not in the list yet: scrolling the list's own scroll area to bring more of its rows in."); state.ListLogged = true; }
        var plan = new WorkflowStep { Kind = "scroll", Selector = list, X = area.ScrollX, TimeoutMs = 8000, Y = Math.Min(end, area.ScrollY + area.ClientHeight * 0.9) };
        try { await ScrollAsync(plan, ct, paceToY: end); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { state.ListDone = true; Log?.Invoke("The list's scroll area could not be scrolled; looking further down the page instead."); }
        return true;
    }

    private async Task<WorkflowStep> SelectTargetCandidateAsync(WorkflowStep step, CancellationToken ct)
    {
        var scored = step.Hints != null && TargetMatch.IdentityKind(step) && !string.IsNullOrWhiteSpace(step.Selector);
        if (step.Candidates.Count == 0 && !scored || step.Kind is "navigate" or "wait" or "manual" or "waitUrl" or "back" or "reload" or "screenshot") return step;
        await WaitForDocumentAsync(ct, step.TimeoutMs);
        EnsureExpectedOrigin(step.Url);
        var primary = ResolveVariables(step.Selector);
        var selectors = step.Candidates.Select(ResolveVariables).Distinct(StringComparer.Ordinal).ToArray();
        var hints = scored ? TargetMatch.HintsJson(step) ?? "null" : "null";
        if (step.Question != null) Log?.Invoke("Target question: applying the user-defined question rule; ignored wording is redacted. Target identity and ambiguity checks remain required.");
        var timer = Stopwatch.StartNew();
        // Nothing found yet: the matcher is asked only after a short wait (a page still rendering), and the page is
        // scrolled to load more of it, as ResolveTargetAsync does.
        var scoreAfter = Math.Clamp(step.TimeoutMs / 4, 750, 2500);
        var discovery = new DiscoveryState();
        TargetChoice? last = null, lastScored = null;
        var scoredAt = long.MinValue / 2;
        while (timer.ElapsedMilliseconds < step.TimeoutMs)
        {
            timer.Stop(); await WaitWhilePausedAsync(ct); timer.Start();
            // The saved selectors are tried on every poll; the whole page is scored at most every ScoreIntervalMs (it reads
            // every candidate, and the page is still rendering what is being waited for).
            var score = scored && (timer.ElapsedMilliseconds >= scoreAfter || discovery.Done) && timer.ElapsedMilliseconds - scoredAt >= TargetMatch.ScoreIntervalMs;
            if (score) scoredAt = timer.ElapsedMilliseconds;
            var raw = await ExecuteScriptAsync($"window.__autoweaver?.findTarget({Js(primary)},{JsonSerializer.Serialize(selectors)},{hints},{(score ? "true" : "false")}) ?? null");
            var choice = JsonSerializer.Deserialize<TargetChoice>(raw, Json);
            last = choice;
            if (score) lastScored = choice;   // the matcher's reasons, for the timeout message
            if (choice?.Count == 1 && !string.IsNullOrEmpty(choice.Selector))
            {
                if (choice.Selector == primary) return step;
                var effective = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(step, Json), Json)!;
                if (choice.Via == "scored")
                {
                    // A transient clone: the saved workflow keeps its recorded selector.
                    effective.Selector = choice.Selector;
                    Log?.Invoke($"'{step.Label}': the saved selector no longer identifies the element; the recorded hints identify one clearly: {string.Join("; ", choice.Reasons)}.");
                    return effective;
                }
                // Keep the selected template, not expanded runtime data, in the transient clone.
                effective.Selector = step.Candidates.First(candidate => ResolveVariables(candidate) == choice.Selector);
                Log?.Invoke("Primary target was absent; using a recorded alternative whose matching candidates agree on one element.");
                return effective;
            }
            if (choice?.Count > 1)
            {
                // Several elements: when the matcher could not tell them apart either, the website has changed.
                if (!scored || choice.Via == "scored") throw new TargetAmbiguousException(string.IsNullOrWhiteSpace(choice.Error) ? "The fallback selectors are ambiguous. Inspect and retarget this step." : choice.Error);
            }
            else if (!string.IsNullOrWhiteSpace(choice?.Error)) throw new InvalidOperationException(choice.Error);
            if (choice is { Count: 0 } && step.Kind == "waitHidden") return step;
            // Scrolling for more of the page alternates with scoring (review 0.20.5): only after a poll the matcher scored,
            // and the poll after each scroll is scored again, so a target the hints alone identify is never scrolled past.
            if (choice is { Count: 0 } && !discovery.Done && timer.ElapsedMilliseconds >= scoreAfter && (!scored || score))
            {
                timer.Stop();
                try { await DiscoverOnceAsync(discovery, ct, hints); }
                finally { timer.Start(); }
                scoredAt = long.MinValue / 2;
                continue;
            }
            await Task.Delay(100, ct);
        }
        if (last?.Via == "contradicted")
            throw new TargetUnavailableException("Target timeout. The recorded position now holds a different element (" + string.Join("; ", last.Reasons) + "), and nothing else matches what was recorded.");
        if (scored && lastScored?.Reasons.Count > 0)
            throw new TargetUnavailableException("Target timeout. Neither the saved selector, its alternatives nor the recorded hints identify one element clearly (" + string.Join("; ", lastScored.Reasons) + ").");
        throw new TargetUnavailableException("Target timeout. Neither the primary selector nor its recorded alternatives identified an element.");
    }

    // ------------------------------------------------------------------------------------------------ drag and drop

    private sealed class ElementBox
    {
        public int Count { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Draggable { get; set; }
        public string Error { get; set; } = "";
    }

    private async Task<ElementBox> BoxAsync(string selector, int timeout, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        ElementBox? box = null;
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop(); await WaitWhilePausedAsync(ct); timer.Start();
            box = JsonSerializer.Deserialize<ElementBox>(await ExecuteScriptAsync($"window.__autoweaver?.boxOf({Js(ResolveVariables(selector))}) ?? null"), Json);
            if (!string.IsNullOrWhiteSpace(box?.Error)) throw new InvalidOperationException(box.Error);
            if (box?.Count > 1) throw new TargetAmbiguousException("The drop target matches several elements. Inspect and retarget this step.");
            if (box is { Count: 1, Width: > 0, Height: > 0 }) return box;
            await Task.Delay(100, ct);
        }
        throw new TargetUnavailableException("Target timeout. The drop target was not found.");
    }

    /// <summary>
    /// Drag step: press on the dragged element, move in small steps (the page sees a real drag, not a jump), re-measure the
    /// drop target just before the end (lists move while dragging), release over it at the recorded fraction of its box.
    /// Pointer-event pages (sortable lists) get the input as it is; an HTML5 draggable element gets the browser's own drag
    /// and drop through DevTools drag interception, so dragstart, dragover and drop fire as for a person.
    /// </summary>
    private async Task DragAsync(WorkflowStep step, ResolvedTarget source, CancellationToken ct)
    {
        var dropSelector = step.Value;
        if (string.IsNullOrWhiteSpace(dropSelector)) throw new InvalidOperationException("A drag step needs the drop target's selector in its Value.");
        var fx = Math.Clamp(double.IsFinite(step.X) ? step.X : .5, 0, 1); var fy = Math.Clamp(double.IsFinite(step.Y) ? step.Y : .5, 0, 1);
        var drop = await BoxAsync(dropSelector, step.TimeoutMs, ct);
        var from = await BoxAsync(step.Selector, step.TimeoutMs, ct);
        var real = UseRealInput;
        // To the dragged element, as for a click (the recorded path is the drag itself, so the approach is plain).
        real = await MoveAsync(source.X, source.Y, null, 0, 0, ct, real);
        await WaitWhilePausedAsync(ct);
        var html5 = from.Draggable && !real;
        BrowserCrashGuard.Trace($"studio drag: draggable={from.Draggable} real={real}");
        var intercepted = new List<string>();
        EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2DevToolsProtocolEventReceivedEventArgs>? onDrag = null;
        Microsoft.Web.WebView2.Core.CoreWebView2DevToolsProtocolEventReceiver? receiver = null;
        if (html5)
        {
            receiver = _browser.LiveCore().GetDevToolsProtocolEventReceiver("Input.dragIntercepted");
            onDrag = (_, e) => { lock (intercepted) intercepted.Add(e.ParameterObjectAsJson); };
            receiver.DevToolsProtocolEventReceived += onDrag;
            await CdpAsync("Input.setInterceptDrags", new { enabled = true }, ct);
        }
        var pressed = false;
        try
        {
            if (real) { if (!await SettleCursorAsync(source.X, source.Y, ct) || !_cursor.TryPress("left")) throw new InvalidOperationException("The drag could not start: the mouse was moving or left the browser. Nothing was dragged."); }
            else await CdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = source.X, y = source.Y, button = "left", buttons = 1, clickCount = 1 }, ct);
            pressed = true;
            await Task.Delay(Math.Max(60, _rhythm.PressHold()), ct);
            // Intermediate moves: a first small one (pages start a drag after a few pixels), then a hand-like path to a point
            // re-measured on the drop target before the last part.
            double ax = source.X, ay = source.Y;
            async Task To(double x, double y)
            {
                if (real) { try { _cursor.Move(x, y); } catch (InvalidOperationException) { throw new InvalidOperationException("The drag was interrupted: AutoWeaver lost the mouse."); } }
                else await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "left", buttons = 1 }, ct);
                _pointerX = x; _pointerY = y; ax = x; ay = y;
            }
            async Task Glide(double tx, double ty, int minSteps)
            {
                var samples = _rhythm.Path(ax, ay, tx, ty, _options.Speed).ToList();
                if (samples.Count < minSteps)
                    samples = Enumerable.Range(1, minSteps).Select(i => new PointerSample(ax + (tx - ax) * i / minSteps, ay + (ty - ay) * i / minSteps, 0)).ToList();
                foreach (var sample in samples)
                {
                    await WaitForInputAsync(ct);
                    await To(sample.X, sample.Y);
                    await Task.Delay(16, ct);
                    if (html5) { lock (intercepted) if (intercepted.Count > 0) return; }
                }
            }
            await To(source.X + 6, source.Y + 4);
            await Task.Delay(30, ct);
            var target = (X: drop.X + drop.Width * fx, Y: drop.Y + drop.Height * fy);
            await Glide(source.X + (target.X - source.X) * .7, source.Y + (target.Y - source.Y) * .7, 8);
            // The browser reports its drag asynchronously (through DevTools): an HTML5 draggable gets a moment to start it,
            // so a late report is never lost by releasing the button first (that would cancel the drag: nothing dropped).
            if (html5)
            {
                var waited = Stopwatch.StartNew();
                while (waited.ElapsedMilliseconds < 2000) { lock (intercepted) if (intercepted.Count > 0) break; await Task.Delay(20, ct); }
            }
            BrowserCrashGuard.Trace($"studio drag: intercepted={intercepted.Count}");
            if (html5 && intercepted.Count > 0)
            {
                // The browser started its own drag and drop: it is replayed as drag events with the page's own drag data.
                string data; lock (intercepted) data = intercepted[0];
                using var parsed = JsonDocument.Parse(data);
                var dragData = parsed.RootElement.GetProperty("data").Clone();
                drop = await BoxAsync(dropSelector, step.TimeoutMs, ct);
                target = (drop.X + drop.Width * fx, drop.Y + drop.Height * fy);
                await CdpAsync("Input.dispatchDragEvent", new { type = "dragEnter", x = target.X, y = target.Y, data = dragData }, ct);
                await Task.Delay(40, ct);
                await CdpAsync("Input.dispatchDragEvent", new { type = "dragOver", x = target.X, y = target.Y, data = dragData }, ct);
                await Task.Delay(60, ct);
                await CdpAsync("Input.dispatchDragEvent", new { type = "drop", x = target.X, y = target.Y, data = dragData }, ct);
                BrowserCrashGuard.Trace("studio drag: dropped");
                await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = target.X, y = target.Y, button = "left", buttons = 0, clickCount = 1 }, ct);
                pressed = false;
                Log?.Invoke($"'{step.Label}': dragged with the browser's drag and drop onto the drop target.");
                return;
            }
            if (html5)
            {
                Log?.Invoke($"'{step.Label}': the page started no browser drag for this draggable element; finishing it as a pointer drag.");
                // Off again, so the rest of the drag is plain pointer input (an intercepted drag would never drop).
                await CdpAsync("Input.setInterceptDrags", new { enabled = false }, ct);
            }
            drop = await BoxAsync(dropSelector, step.TimeoutMs, ct);
            target = (drop.X + drop.Width * fx, drop.Y + drop.Height * fy);
            await Glide(target.X, target.Y, 6);
            await Task.Delay(80, ct);
            if (real) _cursor.Release("left");
            else await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = target.X, y = target.Y, button = "left", buttons = 0, clickCount = 1 }, ct);
            pressed = false;
            await Task.Delay(Random.Shared.Next(35, 96), ct);
        }
        finally
        {
            // Never leave a mouse button down when replay is stopped or paused.
            if (pressed)
            {
                try { if (real) _cursor.Release("left"); else await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = _pointerX, y = _pointerY, button = "left", buttons = 0, clickCount = 1 }, CancellationToken.None); }
                catch (Exception) { /* the page is going away */ }
            }
            if (html5)
            {
                if (receiver != null && onDrag != null) receiver.DevToolsProtocolEventReceived -= onDrag;
                try { await CdpAsync("Input.setInterceptDrags", new { enabled = false }, CancellationToken.None); } catch (Exception) { }
            }
        }
    }
}
