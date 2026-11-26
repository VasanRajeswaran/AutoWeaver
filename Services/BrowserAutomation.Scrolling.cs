using System.Diagnostics;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// Studio replay glides (Fast scrolling, the default): the page-side engine in recorder.js (Services/SmoothScroll.cs)
/// moves the scroll areas; this side starts it, follows it until it has settled, and stops it when the run stops or
/// pauses. The person scrolling during a glide ends it; the run then waits until they are idle and carries on from
/// where they left the page (the caller measures again, so a target they brought into view is not scrolled again).
/// </summary>
public sealed partial class BrowserAutomation
{
    /// <summary>The page's glide state, or an empty value when the page answered with something unreadable (mid-navigation).</summary>
    private async Task<JsonElement> SmoothStateAsync()
    {
        try { return JsonSerializer.Deserialize<JsonElement>(await ExecuteScriptAsync("window.__autoweaver?.smoothState?.() ?? null")); }
        catch (JsonException) { return default; }
    }

    private enum GlideOutcome { NotNeeded, Moved, Unavailable }

    /// <summary>Glides the target's scroll areas until it sits well in view. NotNeeded: it already does (nothing moved).</summary>
    private async Task<GlideOutcome> GlideIntoViewAsync(string selector, CancellationToken ct) =>
        await FollowGlideAsync(await ExecuteScriptAsync($"window.__autoweaver?.smoothIntoView?.({Js(ResolveVariables(selector))}, {SmoothScroll.OptionsJson(_options.Speed)}) ?? null"), ct);

    /// <summary>Glides a scroll area (empty selector: the page) to a position, clamped to its current size.</summary>
    private async Task<GlideOutcome> GlideToAsync(string selector, double x, double y, CancellationToken ct) =>
        await FollowGlideAsync(await ExecuteScriptAsync($"window.__autoweaver?.smoothScrollTo?.({Js(ResolveVariables(selector))}, {Js(x)}, {Js(y)}, {SmoothScroll.OptionsJson(_options.Speed)}) ?? null"), ct);

    private async Task<GlideOutcome> FollowGlideAsync(string raw, CancellationToken ct)
    {
        JsonElement start;
        try { start = JsonSerializer.Deserialize<JsonElement>(raw); } catch (JsonException) { return GlideOutcome.Unavailable; }
        if (start.ValueKind != JsonValueKind.Object || start.TryGetProperty("unavailable", out _) || start.TryGetProperty("error", out _)) return GlideOutcome.Unavailable;
        if (!SmoothScroll.Needed(start)) return GlideOutcome.NotNeeded;
        var clock = Stopwatch.StartNew();
        var bound = SmoothScroll.WaitBoundMs(_options.Speed);
        try
        {
            while (true)
            {
                // Following, not waiting a fixed time: the page reports when the glide has settled.
                await Task.Delay(25, ct);
                if (IsPaused)
                {
                    // Paused: the page holds still where it is; after Resume the caller measures again and glides on.
                    await CancelGlideAsync("paused");
                    await WaitWhilePausedAsync(ct);
                    return GlideOutcome.Moved;
                }
                await WaitWhilePausedAsync(ct);   // the emergency stop key
                var state = await SmoothStateAsync();
                if (state.ValueKind != JsonValueKind.Object) return GlideOutcome.Moved;   // the page changed (navigation): measure again
                if (state.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True)
                {
                    if (clock.ElapsedMilliseconds > bound) { await CancelGlideAsync("timeout"); return GlideOutcome.Unavailable; }
                    continue;
                }
                var result = state.TryGetProperty("result", out var r) ? r : default;
                switch (SmoothScroll.Status(result))
                {
                    case "interrupted": await YieldToPersonAsync(ct); return GlideOutcome.Moved;
                    case "resisted" or "timeout": return GlideOutcome.Unavailable;
                    default: return GlideOutcome.Moved;
                }
            }
        }
        catch (OperationCanceledException) { await CancelGlideAsync("stopped"); throw; }
    }

    /// <summary>The person scrolled (or pressed a key or a mouse button) during a glide: wait until they are idle.</summary>
    private async Task YieldToPersonAsync(CancellationToken ct)
    {
        Log?.Invoke("You scrolled during an automatic scroll: AutoWeaver waits until you stop, then continues from where you left the page.");
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < SmoothScroll.UserWaitMaxMs)
        {
            await WaitWhilePausedAsync(ct);
            var state = await SmoothStateAsync();
            if (state.ValueKind != JsonValueKind.Object || SmoothScroll.Number(state, "idleMs") >= SmoothScroll.UserIdleMs) return;
            await Task.Delay(100, ct);
        }
    }

    private async Task CancelGlideAsync(string reason)
    {
        try { await ExecuteScriptAsync($"window.__autoweaver?.smoothCancel?.({Js(reason)}) ?? false"); }
        catch (Exception) { /* the page is gone or the browser is closing: nothing is moving any more */ }
    }
}
