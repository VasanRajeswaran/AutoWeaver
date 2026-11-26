using System.Globalization;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// Visible, continuous scrolling for replay ("Fast scrolling", the default; "Natural mouse-wheel scrolling" keeps its
/// own wheel input). One page-side engine serves both engines: the Studio puts it inside recorder.js (placeholder
/// <see cref="Placeholder"/>), the Background engine evaluates it through Patchright.
/// <list type="bullet">
/// <item>Every scroll area between the target and the page (nested containers included) glides together, with an eased
/// curve (ease-in-out) over a duration that grows with the distance (<see cref="DurationMs"/>) and is bounded. No fixed
/// sleeps, no randomness: the same page and workflow scroll the same way every time.</item>
/// <item>The destination is the element's actual box, measured again on every frame: content that loads or moves while
/// the page scrolls (lazy sections, infinite or virtual lists, layout shifts, scroll anchoring) is followed, and sticky
/// or fixed bars along an edge (headers, footers, a list's own sticky header) are kept clear of it.</item>
/// <item>A target that is already well placed (three quarters of it or more visible, clear of sticky bars) does not move
/// the page at all.</item>
/// <item>It ends only when the target has stopped moving (or <see cref="SettleMaxMs"/> passed), so the click that follows
/// uses its settled position. Snap points of the moved areas are suspended while gliding and restored after.</item>
/// <item>It stops at once when the run stops or pauses, and yields to the person: trusted wheel, touch, key or mouse-button
/// input during a glide ends it ("interrupted"); the runner waits until the person is idle and continues from there.</item>
/// </list>
/// Time is taken from performance.now(), so a throttled page (a hidden window) still finishes on time, with fewer frames.
/// </summary>
public static class SmoothScroll
{
    public const string Placeholder = "/*autoweaver:smooth-scroll*/null";
    /// <summary>Duration = clamp(BaseMs + PerRootMs·√distance, BaseMs, MaxMs) / speed, never under MinMs.</summary>
    public const double BaseMs = 120, PerRootMs = 10, MaxMs = 1200, MinMs = 60;
    /// <summary>After the glide, at most this long for the target (or the page height) to stop changing.</summary>
    public const double SettleMaxMs = 400;
    /// <summary>After the person scrolled during a glide, the run continues once they have been idle this long.</summary>
    public const int UserIdleMs = 600;
    /// <summary>How long the person may keep scrolling before the run carries on regardless.</summary>
    public const int UserWaitMaxMs = 30000;

    /// <summary>The glide's duration for a distance in pixels at a replay speed (the page computes the same).</summary>
    public static double DurationMs(double distance, double speed = 1)
    {
        var raw = Math.Clamp(BaseMs + PerRootMs * Math.Sqrt(Math.Max(0, distance)), BaseMs, MaxMs);
        return Math.Max(MinMs, raw / Math.Clamp(speed, .1, 10));
    }

    /// <summary>The longest one glide may take, retargets and settling included (the page enforces it too), plus slack.</summary>
    public static int WaitBoundMs(double speed = 1) => (int)(4 * MaxMs / Math.Clamp(speed, .1, 10) + 2 * SettleMaxMs + 3000);

    public static Dictionary<string, double> Options(double speed) => new()
    {
        ["speed"] = Math.Clamp(double.IsFinite(speed) ? speed : 1, .1, 10), ["base"] = BaseMs, ["perRoot"] = PerRootMs, ["max"] = MaxMs, ["min"] = MinMs, ["settle"] = SettleMaxMs
    };

    public static string OptionsJson(double speed) => JsonSerializer.Serialize(Options(speed));

    /// <summary>The Background engine's calls (Patchright evaluates them; the engine is kept per document).</summary>
    private const string Store = "(window[Symbol.for('autoweaver.smoothScroll')] ||= {})";
    /// <summary>(element, options) → { needed, status, distance, duration, ms, frames, moved }; resolves once settled.</summary>
    public static readonly string IntoViewCall = "(e, o) => { const r = (" + Engine + ")(" + Store + ").intoView(e, o); return r.needed ? r.done.then(x => Object.assign(x, { needed: true, distance: r.distance, duration: r.duration })) : { needed: false, status: r.status || 'in-place' }; }";
    /// <summary>(scroll area or null for the page, { x, y, o }) → { needed, status, at: [left, top, maxLeft, maxTop] }.</summary>
    public static readonly string ToPositionCall = "(e, a) => { const read = () => { const t = e || document.scrollingElement || document.documentElement; return [t.scrollLeft, t.scrollTop, Math.max(0, t.scrollWidth - t.clientWidth), Math.max(0, t.scrollHeight - t.clientHeight)]; }; const r = (" + Engine + ")(" + Store + ").toPosition(e, a.x, a.y, a.o); return r.needed ? r.done.then(x => Object.assign(x, { needed: true, distance: r.distance, duration: r.duration, at: read() })) : { needed: false, status: r.status || 'in-place', at: read() }; }";
    public const string CancelCall = "() => { const s = window[Symbol.for('autoweaver.smoothScroll')]; if (s && s.engine) s.engine.cancel('stopped'); return true; }";
    public const string IdleCall = "() => { const s = window[Symbol.for('autoweaver.smoothScroll')]; return s && s.engine ? s.engine.state().idleMs : 1e9; }";

    /// <summary>Reads a page result's status ("" when missing).</summary>
    public static string Status(JsonElement result) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "";
    public static bool Needed(JsonElement result) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("needed", out var n) && n.ValueKind == JsonValueKind.True;
    public static double Number(JsonElement result, string name) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetDouble() : 0;

    public static string Describe(double distance, double ms) => string.Format(CultureInfo.InvariantCulture, "{0:0} px in {1:0} ms", distance, ms);

    /// <summary>
    /// The page-side engine: a factory taking a per-document store and returning
    /// { intoView(element, options), toPosition(area|null, x, y, options), cancel(reason), state() }.
    /// intoView/toPosition return { needed, distance, duration, done: Promise&lt;{ status, ms, frames, moved, corrections, retargets }&gt; }
    /// or { needed: false, status } when nothing has to move. Final statuses: done, resisted (the page would not move
    /// there), interrupted (the person scrolled), detached, superseded, stopped/paused/cancelled, timeout.
    /// </summary>
    public const string Engine = """
(store) => {
  if (store.engine) return store.engine;
  const SCROLLS = /(auto|scroll|overlay)/;
  const now = () => performance.now();
  const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
  const parentOf = n => n.parentElement || (n.getRootNode && n.getRootNode().host) || null;
  const root = () => document.scrollingElement || document.documentElement;
  const offsets = c => { const s = c || root(); return [s.scrollLeft, s.scrollTop]; };
  const limits = c => { const s = c || root(); return [Math.max(0, s.scrollWidth - s.clientWidth), Math.max(0, s.scrollHeight - s.clientHeight)]; };
  const place = (c, x, y) => (c || window).scrollTo({ left: x, top: y, behavior: 'instant' });
  const easeInOut = p => p < .5 ? 4 * p * p * p : 1 - Math.pow(-2 * p + 2, 3) / 2;
  const easeOut = p => 1 - Math.pow(1 - p, 3);
  if (!store.listening) {
    // The person takes over: trusted wheel, touch, key or mouse-button input ends a glide in progress.
    store.listening = true; store.lastInput = -1e9;
    const note = e => { if (!e.isTrusted) return; store.lastInput = now(); if (store.active) store.active.interrupt = true; };
    for (const type of ['wheel', 'touchstart', 'keydown', 'mousedown']) window.addEventListener(type, note, { capture: true, passive: true });
  }
  function options(o) {
    o = o || {};
    const n = (v, d) => Number.isFinite(+v) && +v > 0 ? +v : d;
    return { speed: clamp(n(o.speed, 1), .1, 10), base: n(o.base, 120), perRoot: n(o.perRoot, 10), max: n(o.max, 1200), min: n(o.min, 60), settle: n(o.settle, 400), margin: 8, tolerance: 3 };
  }
  const duration = (d, o) => Math.max(o.min, clamp(o.base + o.perRoot * Math.sqrt(Math.max(0, d)), o.base, o.max) / o.speed);
  // The scroll areas that move the element, innermost first; the page last (null). None inside a fixed layer.
  function levelsOf(el) {
    const list = [];
    if (getComputedStyle(el).position === 'fixed') return list;
    for (let p = parentOf(el); p; p = parentOf(p)) {
      if (p === document.body || p === document.documentElement) continue;
      const s = getComputedStyle(p);
      if (s.position === 'fixed') return list;
      if ((SCROLLS.test(s.overflowY) && p.scrollHeight > p.clientHeight + 1) || (SCROLLS.test(s.overflowX) && p.scrollWidth > p.clientWidth + 1)) list.push(p);
    }
    list.push(null);
    return list;
  }
  function boxOf(c) {
    if (!c) { const d = document.documentElement, std = document.compatMode === 'CSS1Compat'; return { left: 0, top: 0, right: std ? d.clientWidth : innerWidth, bottom: std ? d.clientHeight : innerHeight }; }
    const r = c.getBoundingClientRect(), left = r.left + c.clientLeft, top = r.top + c.clientTop;
    return { left, top, right: left + c.clientWidth, bottom: top + c.clientHeight };
  }
  // Sticky or fixed bars along the top or bottom edge of a scroll area cover part of it.
  function coverOf(c, box, el) {
    const cover = { top: 0, bottom: 0 }, height = box.bottom - box.top;
    for (const lower of [false, true]) {
      const y = lower ? box.bottom - 2 : box.top + 2;
      if (y < 0 || y >= innerHeight) continue;
      for (const f of [.15, .5, .85]) {
        const x = box.left + (box.right - box.left) * f;
        if (x < 0 || x >= innerWidth) continue;
        for (let n = document.elementFromPoint(x, y); n && n !== c && n !== document.body && n !== document.documentElement; n = parentOf(n)) {
          if (n === el || n.contains(el) || el.contains(n)) break;
          const position = getComputedStyle(n).position;
          if (position !== 'fixed' && position !== 'sticky') continue;
          const r = n.getBoundingClientRect();
          if (r.height > 0 && r.height < height * .5) {
            if (!lower && r.top <= box.top + 2) cover.top = Math.max(cover.top, r.bottom - box.top);
            if (lower && r.bottom >= box.bottom - 2) cover.bottom = Math.max(cover.bottom, box.bottom - r.top);
          }
          break;
        }
      }
    }
    return cover;
  }
  // How far to move along one axis (null: leave it, it is well placed). Centred when it fits, else its start shown.
  function aim(a, b, lo, hi, margin, moving) {
    const size = b - a, span = hi - lo;
    if (span <= 4) return null;
    if (!moving) {
      const seen = Math.min(b, hi) - Math.max(a, lo);
      if (seen >= Math.min(size, span) * .75 - .5 && (size > 8 || seen >= size - .5)) return null;
    }
    return size <= span - 2 * margin ? (a + b) / 2 - (lo + hi) / 2 : a - (lo + margin);
  }
  // Where every level must be for the element to sit well in view, from the current layout.
  function targetsFor(el, levels, moving, margin) {
    const raw = el.getBoundingClientRect();
    if (!raw.width && !raw.height) return null;
    let r = { left: raw.left, top: raw.top, right: raw.right, bottom: raw.bottom };
    return levels.map((c, i) => {
      const box = boxOf(c), cover = coverOf(c, box, el);
      const [sx, sy] = offsets(c), [mx, my] = limits(c);
      const dx = aim(r.left, r.right, box.left, box.right, margin, moving[i][0]);
      const dy = aim(r.top, r.bottom, box.top + cover.top, box.bottom - cover.bottom, margin, moving[i][1]);
      if (dx !== null) moving[i][0] = true;
      if (dy !== null) moving[i][1] = true;
      const tx = dx === null ? sx : clamp(sx + dx, 0, mx), ty = dy === null ? sy : clamp(sy + dy, 0, my);
      const ax = tx - sx, ay = ty - sy;
      r = { left: r.left - ax, right: r.right - ax, top: r.top - ay, bottom: r.bottom - ay };
      if (c) {
        // The next level out only has to show the part of this area the element will be in.
        const clip = { left: Math.max(r.left, box.left), right: Math.min(r.right, box.right), top: Math.max(r.top, box.top), bottom: Math.min(r.bottom, box.bottom) };
        r = clip.right > clip.left && clip.bottom > clip.top ? clip : box;
      }
      return [tx, ty];
    });
  }
  const far = (a, b) => Math.max(0, ...a.map((t, i) => Math.max(Math.abs(t[0] - b[i][0]), Math.abs(t[1] - b[i][1]))));
  function schedule(run) {
    // A frame when the page paints; a timer when frames come slowly or not at all (a hidden window, a headless browser
    // painting at 30 Hz); the clock decides the position, so an extra update only adds a finer step.
    let fired = false;
    const go = () => { if (fired) return; fired = true; step(run); };
    requestAnimationFrame(go);
    setTimeout(go, 16);
  }
  function finish(run, status) {
    if (run.status) return;
    run.status = status;
    for (const [s, value] of run.snaps) s.style.scrollSnapType = value;
    if (store.active === run) store.active = null;
    const result = { status, ms: Math.round(now() - run.started), frames: run.frames, moved: Math.round(run.moved), corrections: run.corrections, retargets: run.retargets };
    store.lastResult = result;
    run.resolve(result);
  }
  function step(run) {
    if (run.status) return;
    if (run.interrupt) return finish(run, 'interrupted');
    if (run.el ? !run.el.isConnected : run.levels[0] && !run.levels[0].isConnected) return finish(run, 'detached');
    const t = now();
    if (t - run.started > 4 * run.o.max / run.o.speed + 2 * run.o.settle + 500) return finish(run, 'timeout');
    const targets = run.goal();
    if (!targets) return finish(run, 'detached');
    run.frames++;
    let retarget = false;
    run.levels.forEach((c, i) => {
      const at = offsets(c);
      for (const a of [0, 1]) {
        // The page moved this area itself (scroll anchoring, a script): keep the path relative to where it is.
        const drift = at[a] - run.last[i][a];
        if (Math.abs(drift) > 1) run.from[i][a] += drift;
        // The destination moved (content loaded or shifted, the element moved): head for the new one from here.
        if (Math.abs(targets[i][a] - run.targets[i][a] - (Math.abs(drift) > 1 ? drift : 0)) > 24) retarget = true;
      }
      run.last[i] = at;
    });
    if (retarget && run.retargets < 8) {
      run.retargets++;
      run.from = run.levels.map(offsets);
      run.t0 = t; run.dur = duration(far(targets, run.from), run.o); run.ease = easeOut; run.settleStart = 0; run.stable = 0;
    }
    run.targets = targets;
    const p = clamp((t - run.t0) / run.dur, 0, 1), e = run.ease(p);
    run.levels.forEach((c, i) => {
      const x = run.from[i][0] + (targets[i][0] - run.from[i][0]) * e, y = run.from[i][1] + (targets[i][1] - run.from[i][1]) * e;
      const before = offsets(c);
      if (Math.abs(x - before[0]) >= .5 || Math.abs(y - before[1]) >= .5) place(c, x, y);
      const after = offsets(c);
      run.moved += Math.abs(after[0] - before[0]) + Math.abs(after[1] - before[1]);
      run.last[i] = after;
    });
    if (p < 1) return schedule(run);
    // Arrived: wait until the target (or, for a position, the page height) stops changing; correct if it moved away.
    if (!run.settleStart) run.settleStart = t;
    const away = far(targets, run.last);
    if (away > run.o.tolerance && run.corrections < 3) {
      run.corrections++;
      run.from = run.levels.map(offsets);
      run.t0 = t; run.dur = duration(away, run.o); run.ease = easeOut; run.settleStart = 0; run.stable = 0;
      return schedule(run);
    }
    const rect = run.el ? run.el.getBoundingClientRect() : null;
    const height = (run.levels[0] || root()).scrollHeight;
    const still = rect ? !!run.prevRect && Math.abs(rect.top - run.prevRect.top) < .5 && Math.abs(rect.left - run.prevRect.left) < .5 : height === run.prevHeight;
    run.prevRect = rect; run.prevHeight = height;
    run.stable = still ? run.stable + 1 : 0;
    if (run.stable >= 2 || t - run.settleStart >= run.o.settle) return finish(run, away > run.o.tolerance ? 'resisted' : 'done');
    schedule(run);
  }
  function start(el, levels, goal, moving, o) {
    if (store.active) finish(store.active, 'superseded');
    const first = goal();
    if (!first) return { needed: false, status: 'no-box' };
    const from = levels.map(offsets);
    const distance = far(first, from);
    if (distance < o.tolerance) return { needed: false, status: 'in-place', distance };
    const run = { el, levels, goal, from, last: from.map(p => p.slice()), targets: first, started: now(), t0: now(), dur: duration(distance, o), ease: easeInOut, o,
      frames: 0, retargets: 0, corrections: 0, settleStart: 0, stable: 0, prevRect: null, prevHeight: -1, moved: 0, interrupt: false, status: '', snaps: [] };
    // Snap points would pull every intermediate position back: suspended while gliding, restored after.
    levels.forEach((c, i) => {
      const s = c || root();
      const snap = getComputedStyle(s).scrollSnapType;
      if (snap && snap !== 'none' && moving[i].some(Boolean)) { run.snaps.push([s, s.style.scrollSnapType]); s.style.scrollSnapType = 'none'; }
    });
    run.done = new Promise(resolve => { run.resolve = resolve; });
    store.active = run; store.lastResult = null;
    schedule(run);
    return { needed: true, distance: Math.round(distance), duration: Math.round(run.dur), done: run.done };
  }
  const engine = {
    intoView(el, o) {
      o = options(o);
      const levels = levelsOf(el);
      if (!levels.length) return { needed: false, status: 'fixed' };
      const moving = levels.map(() => [false, false]);
      return start(el, levels, () => targetsFor(el, levels, moving, o.margin), moving, o);
    },
    toPosition(c, x, y, o) {
      o = options(o);
      // A missing coordinate keeps that axis where it is.
      const levels = [c || null], at = offsets(c || null), want = [x == null ? at[0] : Math.max(0, +x || 0), y == null ? at[1] : Math.max(0, +y || 0)];
      return start(null, levels, () => levels.map(l => { const [mx, my] = limits(l); return [clamp(want[0], 0, mx), clamp(want[1], 0, my)]; }), [[true, true]], o);
    },
    cancel(reason) { if (store.active) finish(store.active, String(reason || 'cancelled')); },
    state() { return { active: !!store.active, result: store.lastResult || null, idleMs: Math.round(now() - store.lastInput) }; }
  };
  store.engine = engine;
  return engine;
}
""";
}
