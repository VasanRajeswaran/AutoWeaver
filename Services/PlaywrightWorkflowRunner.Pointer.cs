using System.Diagnostics;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;
public sealed partial class PlaywrightWorkflowRunner
{
    private readonly Dictionary<IPage, (double X, double Y)> _mousePositions = new();
    /// <summary>This run's input style; replaced at the start of every repetition.</summary>
    private InputRhythm _rhythm = new();
    /// <summary>Where the pointer was aimed inside each target, so the press lands where the movement ended.</summary>
    private readonly Dictionary<ILocator, Position> _aims = new();
    // Some choice widgets paint an aria-hidden graphic below a transparent native
    // input. The graphic identifies the option, but cannot receive a locator click.
    // Only accept the same wrapper's single input at the graphic's actual hit point.
    internal const string ChoiceOverlayScript = """
        (face, pinned) => {
        """ + Recipes.RecipeRecoveryCoordinator.ChoiceResolver + """
            if (!face.isConnected || !face.matches('div,span,svg,i') ||
                !face.closest('[aria-hidden="true"]') ||
                face.closest('a,button,label,select,textarea,[role=button],[role=link],[contenteditable=true],[inert],[aria-disabled=true]')) return null;
            const input=choiceFor(face);
            if (!input?.matches('input[type=radio],input[type=checkbox]') || input.matches(':disabled') ||
                input.closest('[inert],[aria-disabled=true]') || input.getRootNode()!==face.getRootNode() ||
                getComputedStyle(input).opacity!=='0') return null;
            const box=face.getBoundingClientRect(), control=input.getBoundingClientRect();
            const x=(box.left+box.right)/2,y=(box.top+box.bottom)/2;
            if (box.width<1 || box.height<1 || !face.getClientRects().length ||
                getComputedStyle(face).visibility!=='visible' || face.getRootNode().elementFromPoint(x,y)!==input) return null;
            if (!pinned) return input;
            if (pinned!==input) return null;
            return [x-control.left-input.clientLeft,y-control.top-input.clientTop];
        }
        """;

    private async Task<bool> TryClickChoiceOverlayAsync(ILocator target, WorkflowStep step, CancellationToken ct)
    {
        if (_aims.ContainsKey(target) || step.Hints?.Tag is not ("div" or "span" or "svg" or "i")) return false;
        ct.ThrowIfCancellationRequested();
        await using var handle = await target.EvaluateHandleAsync(ChoiceOverlayScript);
        if (handle is not IElementHandle input) return false;

        // Pin and recheck both elements after scrolling. A replacement must never
        // turn this into a click on a different choice, even one with the same text.
        var point = await target.EvaluateAsync<float[]?>(ChoiceOverlayScript, input);
        if (point is not { Length: 2 })
            throw new InvalidOperationException("The choice changed before the click. No click was sent.");
        ct.ThrowIfCancellationRequested();
        Log?.Invoke("Click: verified the transparent native choice over its recorded graphic.");
        Interlocked.Increment(ref _pressesDispatched);
        try
        {
            await input.ClickAsync(new() { Position = new Position { X = point[0], Y = point[1] },
                Timeout = step.TimeoutMs, Delay = _rhythm.PressHold() });
        }
        catch (System.TimeoutException ex) when (!ct.IsCancellationRequested)
        {
            // A timeout after dispatch is not a missing locator. Never fall back
            // to another press on the graphic or start another recipe here.
            throw new InvalidOperationException("The native choice click timed out. Its effect is unknown. No second click was sent.", ex);
        }
        return true;
    }

    private async Task MovePointerAsync(IPage page, WorkflowStep step, double x, double y, double speed, CancellationToken ct)
    {
        var start = _mousePositions.GetValueOrDefault(page, (X: 0d, Y: 0d));
        var samples = _rhythm.Path(start.X, start.Y, x, y, speed);
        var viewport = await page.EvaluateAsync<double[]>("[innerWidth, innerHeight]").WaitAsync(ct);
        var clock = Stopwatch.StartNew();
        foreach (var point in samples)
        {
            ct.ThrowIfCancellationRequested();
            var delay = point.TimeMs - clock.ElapsedMilliseconds;
            if (delay > 0) await Task.Delay((int)delay, ct);
            var px = Math.Clamp(point.X, 0, Math.Max(0, viewport[0] - 1));
            var py = Math.Clamp(point.Y, 0, Math.Max(0, viewport[1] - 1));
            await page.Mouse.MoveAsync((float)px, (float)py).WaitAsync(ct);
            _mousePositions[page] = (px, py);
        }
    }
    private async Task MovePointerToTargetAsync(IPage page, ILocator target, WorkflowStep step, double speed, CancellationToken ct)
    {
        // Native zero-size inputs are controlled through a visible associated label.
        var box = await target.BoundingBoxAsync().WaitAsync(ct);
        if (box == null || box.Width <= 0 || box.Height <= 0) return;
        // Wheel input in this run's rhythm (no recorded scroll step needed), then Patchright's scroll as the fallback.
        await BringIntoViewAsync(page, target, step, speed, ct);
        box = await target.BoundingBoxAsync().WaitAsync(ct);
        if (box == null) return;
        _aims.Remove(target);
        var aim = _rhythm.Aim(1, 1);
        var point = await target.EvaluateAsync<double[]?>(PointerHitPoint.Choose, new[] { aim.X, aim.Y }).WaitAsync(ct);
        if (point == null) return;
        // Click positions use the padding box, whereas BoundingBoxAsync includes the border.
        _aims[target] = new Position { X = (float)point[2], Y = (float)point[3] };
        await MovePointerAsync(page, step, box.X + point[0], box.Y + point[1], speed, ct);
    }

    /// <summary>
    /// Drag step (0.20.4): press on the dragged element, move in small steps (a real drag, not a jump), re-measure the drop
    /// target before the end (lists move while dragging), release over it at the recorded fraction of its box. Patchright's
    /// mouse also performs the browser's HTML5 drag and drop (dragstart, dragover, drop) for draggable elements.
    /// </summary>
    private async Task DragAsync(IPage page, ILocator source, WorkflowStep step, string dropSelector, double speed, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dropSelector)) throw new InvalidOperationException("A drag step needs the drop target's selector in its Value.");
        var fx = Math.Clamp(double.IsFinite(step.X) ? step.X : .5, 0, 1); var fy = Math.Clamp(double.IsFinite(step.Y) ? step.Y : .5, 0, 1);
        var dropLocator = Locator(page, step.Context, dropSelector);
        ILocator? drop = null;
        var clock = Stopwatch.StartNew();
        while (drop == null)
        {
            ct.ThrowIfCancellationRequested();
            drop = await SingleAsync(dropLocator, "The drop target is ambiguous; narrow its selector.", ct);
            if (drop != null) break;
            if (clock.ElapsedMilliseconds > step.TimeoutMs) throw new System.TimeoutException("Target unavailable: the drop target was not found.");
            await Task.Delay(100, ct);
        }
        // Both ends in view: the drop target first, then the dragged element (the pointer goes there).
        if (!_naturalScrolling) await GlideIntoViewAsync(drop, speed, ct);
        await drop.ScrollIntoViewIfNeededAsync(new() { Timeout = step.TimeoutMs }).WaitAsync(ct);
        await MovePointerToTargetAsync(page, source, step, speed, ct);
        var start = _mousePositions.GetValueOrDefault(page);
        if (await source.BoundingBoxAsync().WaitAsync(ct) is { } from && (start.X < from.X || start.X > from.X + from.Width || start.Y < from.Y || start.Y > from.Y + from.Height))
        {
            start = (from.X + from.Width / 2, from.Y + from.Height / 2);
            await page.Mouse.MoveAsync((float)start.X, (float)start.Y).WaitAsync(ct);
        }
        async Task To(double x, double y) { await page.Mouse.MoveAsync((float)x, (float)y).WaitAsync(ct); _mousePositions[page] = (x, y); }
        async Task Glide(double tx, double ty, int minSteps)
        {
            var at = _mousePositions.GetValueOrDefault(page);
            var samples = _rhythm.Path(at.X, at.Y, tx, ty, speed).Select(p => (p.X, p.Y)).ToList();
            if (samples.Count < minSteps) samples = Enumerable.Range(1, minSteps).Select(i => (at.X + (tx - at.X) * i / minSteps, at.Y + (ty - at.Y) * i / minSteps)).ToList();
            foreach (var (x, y) in samples) { await To(x, y); await Task.Delay(16, ct); }
        }
        await page.Mouse.DownAsync().WaitAsync(ct);
        var pressed = true;
        try
        {
            await Task.Delay(Math.Max(60, _rhythm.PressHold()), ct);
            await To(start.X + 6, start.Y + 4);   // pages start a drag after a few pixels
            await Task.Delay(30, ct);
            var box = await drop.BoundingBoxAsync().WaitAsync(ct) ?? throw new InvalidOperationException("The drop target disappeared during the drag.");
            await Glide(start.X + (box.X + box.Width * fx - start.X) * .7, start.Y + (box.Y + box.Height * fy - start.Y) * .7, 8);
            box = await drop.BoundingBoxAsync().WaitAsync(ct) ?? throw new InvalidOperationException("The drop target disappeared during the drag.");
            await Glide(box.X + box.Width * fx, box.Y + box.Height * fy, 6);
            await Task.Delay(80, ct);
            await page.Mouse.UpAsync().WaitAsync(ct);
            pressed = false;
        }
        finally
        {
            // Never leave the button down when the run stops.
            if (pressed) { try { await page.Mouse.UpAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { /* the page is closing */ } }
        }
    }

    /// <summary>The point the pointer was aimed at inside this target, or null (Playwright's centre) when it was not moved there.</summary>
    private Position? AimOf(ILocator target) => _aims.GetValueOrDefault(target);
    private async Task WheelScrollAsync(IPage page, ILocator? target, WorkflowStep step, double speed, CancellationToken ct)
    {
        if (!_naturalScrolling)
        {
            // Fast: a visible glide to the recorded position (eased, distance-based, clamped to the current size;
            // SmoothScroll.cs), then confirm it held. Taken over by the person, it carries on from where they left it.
            var goal = new Dictionary<string, object> { ["x"] = Math.Max(0, step.X), ["y"] = Math.Max(0, step.Y), ["o"] = SmoothScroll.Options(speed) };
            for (var pass = 0; pass < 4; pass++)
            {
                System.Text.Json.JsonElement glide;
                try
                {
                    var call = target == null ? page.EvaluateAsync<System.Text.Json.JsonElement>("a => (" + SmoothScroll.ToPositionCall + ")(null, a)", goal) : target.EvaluateAsync<System.Text.Json.JsonElement>(SmoothScroll.ToPositionCall, goal);
                    glide = await call.WaitAsync(TimeSpan.FromMilliseconds(SmoothScroll.WaitBoundMs(speed)), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { await (target != null ? CancelGlideAsync(target) : CancelGlideAsync(page.MainFrame)); throw; }
                catch (System.TimeoutException) { await (target != null ? CancelGlideAsync(target) : CancelGlideAsync(page.MainFrame)); break; }
                var at = glide.TryGetProperty("at", out var a) && a.GetArrayLength() == 4 ? new[] { a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble(), a[3].GetDouble() } : null;
                if (at != null && Math.Abs(Math.Min(step.X, at[2]) - at[0]) < 3 && Math.Abs(Math.Min(step.Y, at[3]) - at[1]) < 3) return;
                if (SmoothScroll.Status(glide) == "interrupted") { await YieldToPersonAsync(target ?? page.Locator("html"), ct); continue; }
                if (!SmoothScroll.Needed(glide) || SmoothScroll.Status(glide) is "resisted" or "timeout") break;
            }
            // The page resisted (scroll hijacking, snapping): fall through to wheel input.
        }
        if (target != null) await MovePointerToTargetAsync(page, target, step, speed, ct);
        else
        {
            var viewport = await page.EvaluateAsync<double[]>("[innerWidth, innerHeight]").WaitAsync(ct);
            await MovePointerAsync(page, step, viewport[0] * (.35 + Random.Shared.NextDouble() * .3), viewport[1] * (.35 + Random.Shared.NextDouble() * .3), speed, ct);
        }
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < Math.Max(step.TimeoutMs, 15000))
        {
            ct.ThrowIfCancellationRequested();
            const string script = "e => {e=e||document.scrollingElement;return [e.scrollLeft,e.scrollTop,Math.max(0,e.scrollWidth-e.clientWidth),Math.max(0,e.scrollHeight-e.clientHeight)]}";
            var offsets = target == null ? await page.EvaluateAsync<double[]>(script, null).WaitAsync(ct) : await target.EvaluateAsync<double[]>(script).WaitAsync(ct);
            var dx = Math.Clamp(step.X, 0, offsets[2]) - offsets[0];
            var dy = Math.Clamp(step.Y, 0, offsets[3]) - offsets[1];
            if (Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
            await page.Mouse.WheelAsync((float)_rhythm.WheelDelta(dx), (float)_rhythm.WheelDelta(dy)).WaitAsync(ct);
            await Task.Delay(_rhythm.WheelPause(speed, Math.Max(Math.Abs(dx), Math.Abs(dy))), ct);
        }
        throw new TimeoutException("Browser wheel input could not reach the requested scroll position.");
    }

    /// <summary>
    /// Types text one character at a time in this run's rhythm. Very long text (over 500 characters) goes in
    /// at once, as in the studio. Focus taken by the page is given back to the field before the next character.
    /// </summary>
    private async Task TypeTextAsync(IPage page, ILocator? target, string text, double speed, CancellationToken ct, Func<bool>? halted = null)
    {
        var owner = page.MainFrame;
        if (target != null)
        {
            var handle = await target.ElementHandleAsync().WaitAsync(ct);
            if (handle != null)
            {
                try { owner = await handle.OwnerFrameAsync().WaitAsync(ct) ?? owner; }
                finally { await handle.DisposeAsync(); }
            }
        }
        var navigated = false;
        EventHandler<IFrame> navigation = (_, frame) => { if (frame == owner || frame == page.MainFrame) navigated = true; };
        bool StopTyping()
        {
            ct.ThrowIfCancellationRequested();
            if (halted?.Invoke() == true) return true; // Fill caller verifies the recorded destination.
            if (navigated) throw new InvalidOperationException("The target page or frame navigated during typing. No further text was sent; the input was not repeated.");
            return false;
        }
        page.FrameNavigated += navigation;
        try
        {
            if (StopTyping()) return;
            if (target != null) await target.FocusAsync().WaitAsync(ct);
            if (StopTyping()) return;
            if (text.Length > 500) { await page.Keyboard.InsertTextAsync(text).WaitAsync(ct); return; }
            string? previous = null;
            foreach (var rune in text.EnumerateRunes())
            {
                if (StopTyping()) return;
                var next = rune.ToString();
                await Task.Delay(_rhythm.KeyDelay(previous, next, speed), ct);
                if (StopTyping()) return;
                if (target != null && !await target.EvaluateAsync<bool>("e => { const a = e.getRootNode().activeElement || document.activeElement; return a === e || e.contains(a); }").WaitAsync(ct))
                {
                    if (StopTyping()) return;
                    await target.FocusAsync().WaitAsync(ct);
                }
                if (StopTyping()) return;
                await page.Keyboard.InsertTextAsync(next).WaitAsync(ct);
                previous = next;
            }
        }
        catch (PlaywrightException) when (navigated && !ct.IsCancellationRequested)
        { if (!StopTyping()) throw; }
        finally { page.FrameNavigated -= navigation; }
    }
}
