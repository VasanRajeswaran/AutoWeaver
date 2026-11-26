using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// Checks only (--recorder-fidelity-check): a loopback website with one page per kind of web application the recorder
/// must handle (a traditional form, a client-routed SPA, dynamically rendered lists, open shadow DOM, a same-origin
/// iframe, an async Save, an infinite feed, a contenteditable editor, a custom dropdown, pointer drag-and-drop, a long
/// page with a sticky header and a nested scroller, and a step counter). The SERVER is the ground truth: it records every
/// document load, every API call with the values it received, when delayed responses completed, and the scroll positions
/// the pages sample (with timestamps). Values are synthetic test values only; nothing leaves this computer.
/// </summary>
internal sealed class RecorderFidelitySite : IAsyncDisposable
{
    public sealed record SiteEvent(long Ms, string Phase, string Kind, IReadOnlyDictionary<string, string> Data);
    public sealed record ScrollSample(string Load, string Path, string Phase, double AbsMs, double PageMs, double Y, double NestedY);
    public sealed record Latency(string Phase, string Kind, double Ms);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<SiteEvent> _events = new();
    private readonly List<ScrollSample> _samples = new();
    private readonly List<Latency> _latency = new();
    public int Port { get; }

    // ---------------------------------------------------------------- behaviour switches (set by the check)
    /// <summary>A label stored with every event (for example "studio:form#2"), so a phase is judged on its own traffic.</summary>
    public volatile string Phase = "idle";
    /// <summary>Replay conditions differ from recording conditions, as on a real website: slower API, later rendering, another order.</summary>
    public volatile bool ReplayConditions;
    public volatile bool RemoveFormSubmit;      // failure case: the target was removed before replay
    public volatile bool AsyncSaveFails;        // failure case: the Save request fails (HTTP 500)
    public volatile int ProductOrderSeed;
    /// <summary>Failure cases for item identity (0.20.4): "removed" (Blue Mug is no longer listed) or "twice" (two identical Blue Mug cards).</summary>
    public volatile string ProductVariant = "";

    public int AsyncSaveDelayMs => ReplayConditions ? 2500 : 400;
    private int FeedDelayMs => ReplayConditions ? 600 : 250;
    private int ProductRenderDelayMs => ReplayConditions ? 1200 : 300;
    private int DropdownOpenDelayMs => ReplayConditions ? 450 : 0;

    public RecorderFidelitySite()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public long Now => _clock.ElapsedMilliseconds;

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
        _stop.Dispose();
        return ValueTask.CompletedTask;
    }

    public void Reset() { lock (_gate) { _events.Clear(); _samples.Clear(); } }
    public List<SiteEvent> Events(string? phase = null) { lock (_gate) return _events.Where(e => phase == null || e.Phase == phase).ToList(); }
    public List<SiteEvent> Events(string phase, string kind) { lock (_gate) return _events.Where(e => e.Phase == phase && e.Kind == kind).ToList(); }
    public List<ScrollSample> Samples(string phase, string path) { lock (_gate) return _samples.Where(s => s.Phase == phase && s.Path == path).ToList(); }
    public List<Latency> Latencies(string phase) { lock (_gate) return _latency.Where(l => l.Phase == phase).ToList(); }

    private void Add(string kind, Dictionary<string, string>? data = null) { lock (_gate) _events.Add(new(Now, Phase, kind, data ?? new())); }

    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            var head = new List<byte>(); var one = new byte[1];
            while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
            { if (await stream.ReadAsync(one, _stop.Token) == 0) return; head.Add(one[0]); if (head.Count > 65536) return; }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return;
            var method = first[0]; var target = first[1];
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) target = new Uri(target).PathAndQuery;   // a proxy-style request line
            var path = target.Split('?')[0];
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl && int.TryParse(cl[15..].Trim(), out var n) ? n : 0;
            var bodyBytes = new byte[Math.Clamp(length, 0, 4 * 1024 * 1024)];
            for (var read = 0; read < bodyBytes.Length;) { var got = await stream.ReadAsync(bodyBytes.AsMemory(read), _stop.Token); if (got == 0) break; read += got; }
            var body = Encoding.UTF8.GetString(bodyBytes);
            async Task Send(int status, string type, string content, string extra = "")
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var reason = status switch { 200 => "OK", 303 => "See Other", 404 => "Not Found", 500 => "Internal Server Error", _ => "OK" };
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n"), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            Task Html(string html) { Add("doc", new() { ["path"] = path }); return Send(200, "text/html; charset=utf-8", html); }
            Task Ok(string json = "{\"ok\":true}") => Send(200, "application/json", json);
            await Route(method, path, query, body, Send, Html, Ok);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static Dictionary<string, string> Query(string query) =>
        query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0].Replace('+', ' '))).ToDictionary(g => g.Key, g => g.Last().Length > 1 ? Uri.UnescapeDataString(g.Last()[1].Replace('+', ' ')) : "");

    private static Dictionary<string, string> JsonFields(string body)
    {
        var fields = new Dictionary<string, string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject()) fields[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
        }
        catch (JsonException) { fields["invalid"] = "true"; }
        return fields;
    }

    private async Task Route(string method, string path, string query, string body, Func<int, string, string, string, Task> send, Func<string, Task> html, Func<string, Task> ok)
    {
        var q = Query(query);
        switch (path)
        {
            case "/ip": await send(200, "text/plain", "203.0.113.7", ""); return;
            case "/favicon.ico": await send(404, "text/plain", "", ""); return;
            // ------------------------------------------------ telemetry from the pages (not part of what a user does)
            case "/api/samples":
            {
                var load = q.GetValueOrDefault("load", ""); var page = q.GetValueOrDefault("path", "");
                var origin = double.TryParse(q.GetValueOrDefault("origin", "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    lock (_gate)
                        foreach (var s in doc.RootElement.EnumerateArray())
                            _samples.Add(new(load, page, Phase, origin + s[0].GetDouble(), s[0].GetDouble(), s[1].GetDouble(), s[2].GetDouble()));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or IndexOutOfRangeException) { }
                await ok("{\"ok\":true}"); return;
            }
            case "/api/lat":
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    lock (_gate) foreach (var s in doc.RootElement.EnumerateArray()) _latency.Add(new(Phase, s[0].GetString() ?? "", s[1].GetDouble()));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or IndexOutOfRangeException) { }
                await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 1. traditional form with a redirect after submit
            case "/form": await html(FormPage()); return;
            case "/form/submit" when method == "POST":
                Add("form.submit", Query(body));
                await send(303, "text/plain", "", $"Location: /form/thanks?ref={Guid.NewGuid():N}\r\n"); return;
            case "/form/thanks": await html(Page("Account created", "<h1>Account created</h1><p id=\"done\">Thank you. Your account is ready.</p>", "")); return;

            // ------------------------------------------------ 2. SPA with client routing (every /spa route serves the shell)
            case var p when p == "/spa" || p.StartsWith("/spa/", StringComparison.Ordinal): await html(SpaPage()); return;
            case "/api/spa/profile" when method == "POST": Add("spa.save", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 3. dynamically rendered components
            case "/dynamic": await html(DynamicPage()); return;
            case "/api/products":
            {
                var items = new[] { ("red-cup", "Red Cup", "£4.00"), ("blue-mug", "Blue Mug", "£6.50"), ("green-plate", "Green Plate", "£8.00"), ("yellow-bowl", "Yellow Bowl", "£5.25") }.ToList();
                if (ReplayConditions)
                {
                    // Another order on every replay (the recorded position of Blue Mug is never where it is now).
                    var rotate = 1 + Math.Abs(ProductOrderSeed) % 3;
                    items = items.Skip(rotate).Concat(items.Take(rotate)).ToList();
                    if (items.FindIndex(i => i.Item1 == "blue-mug") == 1) items.Reverse();
                }
                if (ProductVariant == "removed") items.RemoveAll(i => i.Item1 == "blue-mug");
                if (ProductVariant == "twice") items.Insert(items.FindIndex(i => i.Item1 == "blue-mug") is var at && at >= 0 ? at + 2 > items.Count ? items.Count : at + 2 : 0, ("blue-mug-2", "Blue Mug", "£6.50"));
                await Task.Delay(ReplayConditions ? 300 : 50, _stop.Token);
                await send(200, "application/json", JsonSerializer.Serialize(items.Select(i => new { sku = i.Item1, name = i.Item2, price = i.Item3 })), ""); return;
            }
            case "/api/basket/add" when method == "POST": Add("basket.add", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/api/checkout" when method == "POST": Add("checkout"); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 4. open shadow DOM (two levels)
            case "/shadow": await html(ShadowPage()); return;
            case "/api/shadow/save" when method == "POST": Add("shadow.save", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 5. same-origin iframe
            case "/frame": await html(FramePage()); return;
            case "/frame/inner": await html(FrameInnerPage()); return;
            case "/api/coupon" when method == "POST": Add("coupon", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/api/pay" when method == "POST": Add("pay"); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 6. async API-driven Save (delayed response, then a confirmation)
            case "/async": await html(AsyncPage()); return;
            case "/api/async/save" when method == "POST":
            {
                var fields = JsonFields(body);
                Add("async.save", fields);
                await Task.Delay(AsyncSaveDelayMs, _stop.Token);
                var fails = AsyncSaveFails;
                if (!fails) lock (_gate) _savedNotes.Add(fields.GetValueOrDefault("title", ""));
                await send(fails ? 500 : 200, "application/json", fails ? "{\"ok\":false,\"error\":\"storage unavailable\"}" : "{\"ok\":true}", "");
                Add(fails ? "async.save.failed" : "async.save.done", fields);
                return;
            }
            case "/async/list":
            {
                string[] notes; lock (_gate) notes = _savedNotes.ToArray();
                await html(Page("Notes", "<h1>Notes</h1><ul id=\"notes\">" + string.Concat(notes.Select(t => "<li>" + WebUtility.HtmlEncode(t) + "</li>")) + "</ul>", ""));
                return;
            }

            // ------------------------------------------------ 7. infinite-scroll list with a sticky header and late layout changes
            case "/feed": await html(FeedPage()); return;
            case "/api/feed":
            {
                var page = int.TryParse(q.GetValueOrDefault("page", "1"), out var pg) ? Math.Clamp(pg, 1, 10) : 1;
                Add("feed.page", new() { ["page"] = page.ToString() });
                await Task.Delay(FeedDelayMs, _stop.Token);
                await send(200, "application/json", JsonSerializer.Serialize(Enumerable.Range((page - 1) * 20 + 1, 20).Select(i => new { id = i, title = "Item " + i })), ""); return;
            }
            case "/api/feed/open" when method == "POST": Add("feed.open", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 8. contenteditable editor
            case "/editor": await html(EditorPage()); return;
            case "/api/publish" when method == "POST": Add("publish", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 9. custom dropdown (options rendered in a portal on open)
            case "/dropdown": await html(DropdownPage()); return;
            case "/api/size" when method == "POST": Add("size", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 10. drag-and-drop reordering (pointer events)
            case "/dnd": await html(DndPage()); return;
            case "/api/order" when method == "POST": Add("order", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/dnd5": await html(Dnd5Page()); return;
            // 0.20.4: a list of alike rows two frames deep (a frame inside a frame); another row order on replay.
            // 16. virtualised list in its own scroll area (0.20.5)
            case "/vlist": await html(VirtualListPage()); return;
            case "/api/vlist/open" when method == "POST": Add("vlist.open", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/survey": await html(SurveyPage()); return;
            case "/api/survey/answer" when method == "POST": Add("survey.answer", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/nested": await html(Page("Approvals", "<h1>Approvals</h1><iframe id=\"outer\" src=\"/nested/outer\" style=\"width:640px;height:420px;border:1px solid #888\"></iframe><p id=\"status\" role=\"status\"></p>", "")); return;
            case "/nested/outer": await html(Page("Team", "<h2>Team</h2><iframe id=\"inner\" src=\"/nested/inner\" style=\"width:560px;height:300px;border:1px solid #aaa\"></iframe>", "")); return;
            case "/nested/inner": await html(NestedInnerPage()); return;
            case "/api/approve" when method == "POST": Add("approve", JsonFields(body)); await ok("{\"ok\":true}"); return;
            case "/api/board" when method == "POST": Add("board.move", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 11. long page: sticky header, nested scroll container
            case "/long": await html(LongPage()); return;
            case "/api/long/click" when method == "POST": Add("long.click", JsonFields(body)); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 12. step counter (live step deletion)
            case "/counter": await html(CounterPage()); return;
            case "/api/hit": Add("hit", q); await ok("{\"ok\":true}"); return;

            // ------------------------------------------------ 13. a code field that submits itself (navigation right after typing)
            case "/otp": await html(OtpPage()); return;
            case "/otp/verify":
                Add("otp.verify", q);
                await html(Page("Verified", "<h1>Verified</h1><p id=\"done\">The code was accepted.</p>", "")); return;

            // ------------------------------------------------ the sampler's calibration page
            case "/calibrate": await html(CalibratePage()); return;
        }
        await send(404, "text/plain", "not found", "");
    }

    private readonly List<string> _savedNotes = new();
    public void ClearNotes() { lock (_gate) _savedNotes.Clear(); }

    // ================================================================ pages

    /// <summary>Every page: input-to-handler latency (all listeners, the recorder's included) and, where asked, scroll
    /// positions sampled on scroll events, animation frames and a fast timer, sent to the server with page timestamps.</summary>
    private const string Common = """
        (() => {
          const Q = { lat: [], s: [], load: Math.random().toString(36).slice(2), last: '' };
          window.__qaTelemetry = Q;
          for (const t of ['click', 'input', 'keydown']) window.addEventListener(t, e => { if (e.isTrusted) Q.lat.push([t, Math.max(0, performance.now() - e.timeStamp)]); }, false);
          const sampling = () => document.documentElement.dataset.sample === '1';
          function snap() {
            if (!sampling()) return;
            const n = document.querySelector('[data-qa-scroll]');
            const y = Math.round(scrollY), ny = n ? Math.round(n.scrollTop) : 0, k = y + ',' + ny;
            if (k === Q.last) return;
            Q.last = k; Q.s.push([Math.round(performance.now() * 10) / 10, y, ny]);
          }
          addEventListener('scroll', snap, { capture: true, passive: true });
          (function frame() { snap(); requestAnimationFrame(frame); })();
          setInterval(snap, 8);
          function ship() {
            try {
              if (Q.lat.length) navigator.sendBeacon('/api/lat', JSON.stringify(Q.lat.splice(0)));
              if (Q.s.length) navigator.sendBeacon('/api/samples?load=' + Q.load + '&origin=' + performance.timeOrigin.toFixed(1) + '&path=' + encodeURIComponent(location.pathname), JSON.stringify(Q.s.splice(0)));
            } catch (_) { }
          }
          setInterval(ship, 150);
          addEventListener('pagehide', ship);
        })();
        """;

    private string Page(string title, string body, string script, bool sample = false, object? config = null) =>
        "<!doctype html><html lang=\"en\"" + (sample ? " data-sample=\"1\"" : "") + "><head><meta charset=\"utf-8\"><title>" + WebUtility.HtmlEncode(title) + "</title>"
        + "<style>body{font:15px/1.45 'Segoe UI',sans-serif;margin:0;padding:16px;color:#111;background:#fff}button{font:inherit;padding:8px 14px;margin:4px}input,select,textarea{font:inherit;padding:6px;margin:4px}label{display:inline-block;margin:6px 0}</style>"
        + "<script>window.QA=" + JsonSerializer.Serialize(config ?? new { }) + ";" + Common + "</script></head><body>" + body
        + (script.Length > 0 ? "<script>" + script + "</script>" : "") + "</body></html>";

    private string FormPage() => Page("Create account", """
        <h1>Create account</h1>
        <form method="post" action="/form/submit" data-qa="signup">
          <div><label>Full name <input name="fullname" data-qa="fullname" autocomplete="off"></label></div>
          <div><label>Email address <input name="email" type="email" data-qa="email" autocomplete="off"></label></div>
          <div><label>Country <select name="country" data-qa="country"><option value="">Choose…</option><option value="at">Austria</option><option value="be">Belgium</option><option value="ca">Canada</option><option value="dk">Denmark</option></select></label></div>
          <div><label data-qa="newsletter-label"><input type="checkbox" name="newsletter" value="yes" data-qa="newsletter"> Send me the newsletter</label></div>
          <fieldset><legend>Plan</legend>
            <label data-qa="plan-basic-label"><input type="radio" name="plan" value="basic" data-qa="plan-basic" checked> Basic</label>
            <label data-qa="plan-pro-label"><input type="radio" name="plan" value="pro" data-qa="plan-pro"> Pro</label>
          </fieldset>
        """ + (RemoveFormSubmit ? "" : "<button type=\"submit\" data-qa=\"submit\">Create account</button>") + "</form>", "");

    private string SpaPage() => Page("Account app", """
        <nav><a href="/spa/home" data-qa="nav-home">Home</a> · <a href="/spa/profile" data-qa="nav-profile">Profile</a></nav><main id="view"></main>
        """, """
        const views = {
          '/spa/home': () => '<h1>Welcome</h1><p>Open Profile to edit your details.</p>',
          '/spa/profile': () => '<h1>Profile</h1><div><label>Display name <input data-qa="display-name" id="dn" autocomplete="off"></label></div><div><label>Bio <textarea data-qa="bio" id="bio"></textarea></label></div><div id="actions"></div><p id="status" role="status"></p>'
        };
        function route() { return location.pathname === '/spa' ? '/spa/home' : location.pathname; }
        function renderActions() {
          const a = document.getElementById('actions'); if (!a) return;
          const b = document.createElement('button'); b.type = 'button'; b.textContent = 'Save profile'; b.dataset.qa = 'save-profile'; b.onclick = save;
          a.replaceChildren(b);   // a re-render replaces the node, as a virtual-DOM framework with a changed key does
        }
        function render() {
          const view = document.getElementById('view');
          view.innerHTML = (views[route()] || views['/spa/home'])();
          if (route() === '/spa/profile') { renderActions(); setTimeout(renderActions, 250); view.addEventListener('input', renderActions); }
        }
        document.addEventListener('click', e => {
          const a = e.target.closest && e.target.closest('a[href^="/spa/"]'); if (!a) return;
          e.preventDefault(); history.pushState({}, '', a.getAttribute('href')); render();
        });
        addEventListener('popstate', render);
        async function save() {
          const s = document.getElementById('status'); s.textContent = 'Saving…';
          const r = await fetch('/api/spa/profile', { method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ displayName: document.getElementById('dn').value, bio: document.getElementById('bio').value, route: location.pathname }) });
          s.textContent = r.ok ? 'Profile saved' : 'Save failed';
        }
        render();
        """);

    private string DynamicPage() => Page("Shop", """
        <h1>Shop</h1><div id="basket" role="status">Basket: 0</div><section id="list" aria-busy="true">Loading products…</section><div id="checkout"></div>
        <style>.card{display:inline-block;width:180px;margin:6px;padding:8px;border:1px solid #bbb;vertical-align:top}</style>
        """, """
        const basket = [];
        setTimeout(async () => {
          const items = await (await fetch('/api/products')).json();
          const list = document.getElementById('list'); list.innerHTML = '';
          for (const it of items) {
            const a = document.createElement('article'); a.className = 'card';
            a.innerHTML = '<h3></h3><p class="price"></p><button type="button" class="add">Add to basket</button>';
            a.querySelector('h3').textContent = it.name; a.querySelector('.price').textContent = it.price;
            a.querySelector('.add').onclick = async () => {
              await fetch('/api/basket/add', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sku: it.sku }) });
              basket.push(it.sku); document.getElementById('basket').textContent = 'Basket: ' + basket.length; showCheckout();
            };
            list.append(a);
          }
          list.removeAttribute('aria-busy');
        }, QA.renderDelay);
        function showCheckout() {
          const c = document.getElementById('checkout'); if (c.firstChild) return;
          const b = document.createElement('button'); b.type = 'button'; b.textContent = 'Checkout'; b.dataset.qa = 'checkout';
          b.onclick = async () => { await fetch('/api/checkout', { method: 'POST' }); document.getElementById('basket').textContent += ' · Order placed'; };
          c.append(b);
        }
        """, config: new { renderDelay = ProductRenderDelayMs });

    private string ShadowPage() => Page("Nickname", """
        <h1>Account</h1><qa-profile-card></qa-profile-card><p id="status" role="status"></p>
        """, """
        class QaInner extends HTMLElement {
          constructor() {
            super(); const r = this.attachShadow({ mode: 'open' });
            r.innerHTML = '<button type="button" data-qa="shadow-save">Save nickname</button>';
            r.querySelector('button').onclick = () => this.dispatchEvent(new CustomEvent('qa-save', { bubbles: true, composed: true }));
          }
        }
        customElements.define('qa-inner', QaInner);
        class QaCard extends HTMLElement {
          constructor() {
            super(); const r = this.attachShadow({ mode: 'open' });
            r.innerHTML = '<style>:host{display:block;border:1px solid #bbb;padding:12px;width:460px}</style><label>Nickname <input data-qa="nickname" name="nickname" autocomplete="off"></label><qa-inner></qa-inner>';
            this.addEventListener('qa-save', async () => {
              const v = r.querySelector('input').value;
              const res = await fetch('/api/shadow/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ nickname: v }) });
              document.getElementById('status').textContent = res.ok ? 'Nickname saved' : 'Save failed';
            });
          }
        }
        customElements.define('qa-profile-card', QaCard);
        """);

    private string FramePage() => Page("Checkout", """
        <h1>Checkout</h1><iframe id="qa-frame" title="Coupon" src="/frame/inner" style="width:520px;height:200px;border:1px solid #999"></iframe>
        <p><button type="button" data-qa="pay">Pay now</button></p><p id="status" role="status"></p>
        """, """
        document.querySelector('[data-qa=pay]').onclick = async () => { const r = await fetch('/api/pay', { method: 'POST' }); document.getElementById('status').textContent = r.ok ? 'Paid' : 'Payment failed'; };
        """);

    private string FrameInnerPage() => Page("Coupon", """
        <label>Coupon code <input data-qa="coupon" name="coupon" autocomplete="off"></label><button type="button" data-qa="apply">Apply</button><p id="msg" role="status"></p>
        """, """
        document.querySelector('[data-qa=apply]').onclick = async () => {
          const v = document.querySelector('[data-qa=coupon]').value;
          const r = await fetch('/api/coupon', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code: v }) });
          document.getElementById('msg').textContent = r.ok ? 'Coupon applied' : 'Coupon rejected';
        };
        """);

    private string AsyncPage() => Page("New note", """
        <h1>New note</h1><div><label>Title <input data-qa="title" name="title" autocomplete="off"></label></div>
        <button type="button" data-qa="save">Save</button> <span id="status" role="status"></span>
        <p><a href="/async/list" data-qa="back">Back to list</a></p>
        """, """
        document.querySelector('[data-qa=save]').onclick = async (e) => {
          const b = e.currentTarget; b.disabled = true; const s = document.getElementById('status'); s.textContent = 'Saving…';
          try {
            const r = await fetch('/api/async/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ title: document.querySelector('[data-qa=title]').value }) });
            s.textContent = r.ok ? 'Saved.' : 'Save failed';
          } catch (_) { s.textContent = 'Save failed'; }
          b.disabled = false;
        };
        """);

    private string FeedPage() => Page("Feed", """
        <header style="position:sticky;top:0;background:#fff;height:56px;border-bottom:1px solid #ccc;z-index:5;display:flex;align-items:center"><b>Feed</b></header>
        <ol id="feed" style="padding-left:40px"></ol><div id="sentinel" style="height:40px">Loading…</div><p id="status" role="status" style="position:fixed;right:12px;bottom:6px;background:#fff"></p>
        """, """
        let page = 0, loading = false;
        async function more() {
          if (loading || page >= 6) return; loading = true;
          const items = await (await fetch('/api/feed?page=' + (page + 1))).json(); page++;
          const ol = document.getElementById('feed');
          for (const it of items) {
            const li = document.createElement('li'); li.className = 'item'; li.style.cssText = 'min-height:56px;border-bottom:1px solid #eee;padding:6px';
            li.innerHTML = '<span class="t"></span> <button type="button" class="open">Open</button><div class="media" style="height:0;background:#eef"></div>';
            li.querySelector('.t').textContent = it.title;
            li.querySelector('.open').onclick = async () => {
              await fetch('/api/feed/open', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id: it.id }) });
              document.getElementById('status').textContent = 'Opened ' + it.title;
            };
            ol.append(li);
            // Late layout change: media above later items grows after they are rendered (images arriving).
            setTimeout(() => { li.querySelector('.media').style.height = (it.id % 3 === 0 ? 70 : 16) + 'px'; }, 150 + (it.id % 5) * 40);
          }
          loading = false;
          const s = document.getElementById('sentinel'); const r = s.getBoundingClientRect(); if (r.top < innerHeight + 200) setTimeout(more, 0);
        }
        new IntersectionObserver(es => { if (es.some(e => e.isIntersecting)) more(); }, { rootMargin: '200px' }).observe(document.getElementById('sentinel'));
        """, sample: true);

    private string EditorPage() => Page("Write a post", """
        <h1>Write a post</h1>
        <div contenteditable="true" data-qa="editor" role="textbox" aria-multiline="true" aria-label="Post body" style="min-height:120px;width:520px;border:1px solid #888;padding:8px"></div>
        <button type="button" data-qa="publish">Publish</button><p id="status" role="status"></p>
        """, """
        document.querySelector('[data-qa=publish]').onclick = async () => {
          const ed = document.querySelector('[data-qa=editor]');
          const r = await fetch('/api/publish', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ text: ed.innerText }) });
          document.getElementById('status').textContent = r.ok ? 'Published' : 'Publish failed';
        };
        """);

    private string DropdownPage() => Page("Choose a size", """
        <h1>Choose a size</h1>
        <div role="combobox" aria-haspopup="listbox" aria-expanded="false" aria-label="Size" tabindex="0" data-qa="size" style="display:inline-block;border:1px solid #888;padding:6px 10px;min-width:160px;cursor:pointer">Choose a size</div>
        <div style="height:140px"></div><button type="button" data-qa="save-size">Save size</button><p id="status" role="status"></p>
        """, """
        let value = '';
        const trigger = document.querySelector('[data-qa=size]');
        function close() { document.getElementById('size-list')?.remove(); trigger.setAttribute('aria-expanded', 'false'); }
        trigger.addEventListener('click', () => {
          if (document.getElementById('size-list') || trigger.getAttribute('aria-expanded') === 'true') { close(); return; }
          trigger.setAttribute('aria-expanded', 'true');
          setTimeout(() => {
            const r = trigger.getBoundingClientRect();
            const ul = document.createElement('ul'); ul.id = 'size-list'; ul.setAttribute('role', 'listbox');
            ul.style.cssText = 'position:absolute;left:' + (r.left + scrollX) + 'px;top:' + (r.bottom + scrollY) + 'px;list-style:none;margin:0;padding:4px;background:#fff;border:1px solid #888;z-index:9;min-width:160px';
            for (const [v, t] of [['s', 'Small'], ['m', 'Medium'], ['l', 'Large']]) {
              const li = document.createElement('li'); li.setAttribute('role', 'option'); li.textContent = t; li.style.padding = '6px 10px';
              li.onclick = () => { value = v; trigger.textContent = t; close(); };
              ul.append(li);
            }
            document.body.append(ul);
          }, QA.openDelay);
        });
        document.querySelector('[data-qa=save-size]').onclick = async () => {
          const r = await fetch('/api/size', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ size: value }) });
          document.getElementById('status').textContent = r.ok ? 'Size saved' : 'Save failed';
        };
        """, config: new { openDelay = DropdownOpenDelayMs });

    private string DndPage() => Page("Prioritise", """
        <h1>Prioritise</h1><ul id="list" style="list-style:none;padding:0;width:320px"></ul><button type="button" data-qa="save-order">Save order</button><p id="status" role="status"></p>
        """, """
        let order = ['Alpha', 'Bravo', 'Charlie', 'Delta'];
        function render() {
          const ul = document.getElementById('list'); ul.innerHTML = '';
          for (const n of order) {
            const li = document.createElement('li'); li.dataset.name = n; li.textContent = n; li.setAttribute('aria-roledescription', 'sortable item');
            li.style.cssText = 'padding:12px;margin:4px;border:1px solid #888;background:#f6f6f6;user-select:none;touch-action:none;cursor:grab';
            ul.append(li);
          }
        }
        let drag = null;
        document.addEventListener('pointerdown', e => { const li = e.target.closest && e.target.closest('#list li'); if (!li) return; drag = { name: li.dataset.name, moved: false }; });
        document.addEventListener('pointermove', e => { if (drag && e.buttons) drag.moved = true; });
        document.addEventListener('pointerup', e => {
          if (!drag) return; const d = drag; drag = null; if (!d.moved) return;
          const over = [...document.querySelectorAll('#list li')].find(li => { const r = li.getBoundingClientRect(); return e.clientY >= r.top && e.clientY <= r.bottom; });
          if (!over || over.dataset.name === d.name) return;
          order.splice(order.indexOf(d.name), 1); order.splice(order.indexOf(over.dataset.name), 0, d.name); render();
        });
        render();
        document.querySelector('[data-qa=save-order]').onclick = async () => {
          const r = await fetch('/api/order', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ order: order.join(',') }) });
          document.getElementById('status').textContent = r.ok ? 'Order saved' : 'Save failed';
        };
        """);

    // 0.20.4: HTML5 drag and drop (draggable cards, dragstart/dragover/drop with dataTransfer). On replay the cards come in
    // the other order, so only the card's identity (its text) finds it.
    private string Dnd5Page() => Page("Board", """
        <h1>Board</h1>
        <div id="todo" class="zone" style="display:inline-block;vertical-align:top;width:260px;min-height:220px;margin:8px;padding:8px;border:2px dashed #999"><h2>To do</h2></div>
        <div id="done" class="zone" style="display:inline-block;vertical-align:top;width:260px;min-height:220px;margin:8px;padding:8px;border:2px dashed #999"><h2>Done</h2></div>
        <p id="status" role="status"></p>
        """, """
        const cards = QA.reversed ? [['email', 'Answer email'], ['report', 'Write report']] : [['report', 'Write report'], ['email', 'Answer email']];
        for (const [id, text] of cards) {
          const c = document.createElement('div'); c.className = 'card'; c.draggable = true; c.dataset.id = id; c.textContent = text;
          c.style.cssText = 'padding:10px;margin:6px 0;background:#eef;border:1px solid #88a;cursor:move';
          c.addEventListener('dragstart', e => { e.dataTransfer.setData('text/plain', id); e.dataTransfer.effectAllowed = 'move'; });
          document.getElementById('todo').append(c);
        }
        for (const zone of document.querySelectorAll('.zone')) {
          zone.addEventListener('dragover', e => { e.preventDefault(); e.dataTransfer.dropEffect = 'move'; });
          zone.addEventListener('drop', async e => {
            e.preventDefault();
            const id = e.dataTransfer.getData('text/plain'), card = document.querySelector('.card[data-id="' + id + '"]');
            if (!card) return;
            zone.append(card);
            await fetch('/api/board', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id, zone: zone.id }) });
            document.getElementById('status').textContent = 'Moved ' + id + ' to ' + zone.id;
          });
        }
        """, config: new { reversed = ReplayConditions });

    // 16. A list that renders only the rows in view (a virtualised list), inside its own scroll area; the page itself does
    // not scroll. On replay 40 new rows come first, so the recorded scroll position no longer shows the recorded row.
    private string VirtualListPage() => Page("Tickets", """
        <h1>Tickets</h1>
        <div id="vlist" role="list" aria-label="Tickets" style="height:320px;width:460px;overflow:auto;border:1px solid #888"><div id="spacer" style="position:relative"></div></div>
        <p id="status" role="status"></p>
        """, """
        const rowH = 40, rows = [];
        for (let i = 1; i <= QA.shift; i++) rows.push({ id: 'd' + i, title: 'Draft ' + i });
        for (let i = 1; i <= 200; i++) rows.push({ id: String(i), title: 'Ticket ' + i });
        const list = document.getElementById('vlist'), spacer = document.getElementById('spacer');
        spacer.style.height = rows.length * rowH + 'px';
        function render() {
          const first = Math.max(0, Math.floor(list.scrollTop / rowH) - 3), last = Math.min(rows.length, first + Math.ceil(list.clientHeight / rowH) + 6);
          spacer.textContent = '';
          for (let i = first; i < last; i++) {
            const it = rows[i], row = document.createElement('div');
            row.className = 'row'; row.setAttribute('role', 'listitem');
            row.style.cssText = 'position:absolute;left:0;right:0;height:' + rowH + 'px;top:' + i * rowH + 'px;box-sizing:border-box;border-bottom:1px solid #eee;padding:2px 8px';
            row.innerHTML = '<span class="t"></span> <button type="button" class="open" style="margin:0 0 0 12px;padding:4px 10px">Open</button>';
            row.querySelector('.t').textContent = it.title;
            row.querySelector('.open').onclick = async () => {
              await fetch('/api/vlist/open', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id: it.id }) });
              document.getElementById('status').textContent = 'Opened ' + it.title;
            };
            spacer.append(row);
          }
        }
        list.addEventListener('scroll', render, { passive: true });
        render();
        """, config: new { shift = ReplayConditions ? 40 : 0 });

    // 17. A survey (0.20.6): questions, each a set of radio answers, and "Decorations" is an answer in three of them, as on
    // a real customer survey. The first question has custom answer rows (a hidden radio button and its text; the page
    // selects the answer on a click, so the click is what is recorded), in a structure without names
    // (#content > div > fieldset > div > div). The second has native radio buttons with question-specific ids and labels.
    // The third is a radiogroup of role=radio answers named by a heading through aria-labelledby (a generated id). On
    // replay the questions come in the other order and so do the answers: only the question tells the answers apart.
    private string SurveyPage() => Page("Seasonal survey", """
        <h1>Seasonal survey</h1><div id="content"></div><p id="status" role="status"></p>
        """, """
        const post = (q, a) => fetch('/api/survey/answer', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ q, a }) })
          .then(() => { document.getElementById('status').textContent = 'Answered ' + q + ': ' + a; });
        const order = list => QA.reversed ? list.slice().reverse() : list;
        const questions = {
          noticed: () => {
            const wrap = document.createElement('div');
            wrap.innerHTML = '<fieldset><legend>Which of these did you notice in store?</legend><div class="answers"></div></fieldset>';
            for (const a of order(['Lights', 'Decorations', 'Music'])) {
              const row = document.createElement('div'); row.className = 'opt'; row.style.cssText = 'position:relative;padding:4px 0;cursor:pointer';
              row.innerHTML = '<input type="radio" name="noticed" tabindex="-1" aria-hidden="true" style="position:absolute;left:0;top:0;opacity:0;pointer-events:none"><span class="txt"></span>';
              row.querySelector('input').value = a.toLowerCase(); row.querySelector('.txt').textContent = a;
              row.addEventListener('click', () => { row.querySelector('input').checked = true; post('noticed', a.toLowerCase()); });
              wrap.querySelector('.answers').append(row);
            }
            return wrap;
          },
          easytofind: () => {
            const wrap = document.createElement('div');
            wrap.innerHTML = '<fieldset><legend>Which of these were easy to find?</legend><div class="answers"></div></fieldset>';
            for (const a of order(['Decorations', 'Food', 'Gifts'])) {
              const row = document.createElement('div'); row.className = 'opt';
              row.innerHTML = '<input type="radio" name="easytofind"><label><span class="txt"></span></label>';
              const input = row.querySelector('input'), id = 'onf_q_seasonal_easytofind_' + a.toLowerCase();
              input.id = id; input.value = a.toLowerCase(); row.querySelector('label').htmlFor = id; row.querySelector('.txt').textContent = a;
              input.addEventListener('change', () => post('easytofind', a.toLowerCase()));
              wrap.querySelector('.answers').append(row);
            }
            return wrap;
          },
          liked: () => {
            const wrap = document.createElement('div');
            wrap.innerHTML = '<h3 id=":r3:">Which would you like more of?</h3><div role="radiogroup" aria-labelledby=":r3:"></div>';
            for (const a of order(['Lights', 'Decorations', 'Trees'])) {
              const option = document.createElement('div'); option.className = 'opt'; option.setAttribute('role', 'radio'); option.setAttribute('aria-checked', 'false'); option.tabIndex = 0;
              option.style.cssText = 'padding:4px 0;cursor:pointer';
              option.innerHTML = '<span class="txt"></span>'; option.querySelector('.txt').textContent = a;
              option.addEventListener('click', () => {
                for (const other of option.parentElement.children) other.setAttribute('aria-checked', String(other === option));
                post('liked', a.toLowerCase());
              });
              wrap.querySelector('[role=radiogroup]').append(option);
            }
            return wrap;
          },
        };
        const content = document.getElementById('content');
        for (const key of order(['noticed', 'easytofind', 'liked'])) content.append(questions[key]());
        """, config: new { reversed = ReplayConditions });

    private string NestedInnerPage() => Page("People", """
        <table id="people"><tbody></tbody></table><p id="status" role="status"></p>
        """, """
        const names = QA.reversed ? ['Eve', 'Dana', 'Carl', 'Bea', 'Ann'] : ['Ann', 'Bea', 'Carl', 'Dana', 'Eve'];
        const body = document.querySelector('#people tbody');
        for (const n of names) {
          const tr = document.createElement('tr');
          tr.innerHTML = '<td class="who"></td><td><button type="button">Approve</button></td>';
          tr.querySelector('.who').textContent = n;
          tr.querySelector('button').onclick = async () => {
            await fetch('/api/approve', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: n }) });
            document.getElementById('status').textContent = 'Approved ' + n;
          };
          body.append(tr);
        }
        """, config: new { reversed = ReplayConditions });

    private string LongPage()
    {
        var sections = new StringBuilder();
        for (var i = 1; i <= 12; i++)
        {
            sections.Append($"<section id=\"s{i}\" style=\"min-height:420px;border-bottom:1px solid #ddd;padding:8px 0\"><button type=\"button\" data-qa=\"read-{i}\" class=\"act\" data-id=\"read-{i}\">Mark section {i} read</button><h2>Section {i}</h2><p>Report text for section {i}.</p>");
            if (i == 8)
            {
                sections.Append("<div data-qa-scroll id=\"panel\" data-qa=\"panel\" style=\"height:300px;width:520px;overflow:auto;border:2px solid #557\">");
                for (var r = 1; r <= 80; r++) sections.Append($"<div style=\"height:44px;border-bottom:1px solid #eee;display:flex;align-items:center;gap:8px\">Row {r} <button type=\"button\" class=\"act\" data-qa=\"approve-{r}\" data-id=\"approve-{r}\">Approve row {r}</button></div>");
                sections.Append("</div>");
            }
            sections.Append("</section>");
        }
        return Page("Long report", """
            <header id="top" data-qa="header" style="position:sticky;top:0;height:80px;background:#234;color:#fff;z-index:10;display:flex;align-items:center;gap:12px;padding:0 12px;margin:-16px -16px 0"><b>Quarterly report</b><button type="button" class="act" data-qa="finish" data-id="finish">Finish review</button></header>
            <main>
            """ + sections + "</main>", """
            document.addEventListener('click', e => {
              if (!e.isTrusted) return;
              const b = e.target.closest && e.target.closest('button.act');
              const id = b ? b.dataset.id : (e.target.closest && e.target.closest('#top') ? 'header-miss' : 'page-miss');
              fetch('/api/long/click', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id }) });
            });
            """, sample: true);
    }

    private string CounterPage() => Page("Steps", "<h1>Steps</h1>" + string.Concat(Enumerable.Range(1, 8).Select(i =>
        $"<button type=\"button\" data-qa=\"b-{i}\" data-b=\"{i}\">Step {i}</button>")) + "<p id=\"status\" role=\"status\"></p>", """
        for (const b of document.querySelectorAll('button[data-b]')) b.onclick = () => { fetch('/api/hit?b=' + b.dataset.b); document.getElementById('status').textContent = 'Hit ' + b.dataset.b; };
        """);

    private string OtpPage() => Page("Verify", """
        <h1>Enter your code</h1><form action="/otp/verify" method="get"><label>Code <input name="code" data-qa="code" inputmode="numeric" maxlength="6" autocomplete="off"></label></form>
        """, """
        const code = document.querySelector('[data-qa=code]');
        code.addEventListener('input', () => { if (code.value.length === 6) code.form.submit(); });   // no button: the page leaves at once
        """);

    /// <summary>A known stepwise scroll (30 steps of 50 px, 20 ms apart, by timer): proves the sampler sees intermediate positions.</summary>
    private string CalibratePage() => Page("Calibrate", "<h1>Calibration</h1><div style=\"height:6000px\"></div>", """
        setTimeout(() => { let i = 0; const t = setInterval(() => { i++; scrollTo(0, i * 50); if (i >= 30) clearInterval(t); }, 20); }, 300);
        """, sample: true);
}
