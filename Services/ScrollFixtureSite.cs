using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services;

/// <summary>
/// Checks only (--scroll-playback-check): a loopback website for scroll playback. Every page samples its scroll
/// positions with timestamps (scroll events, animation frames and a 5 ms timer, changes only) and, on any click,
/// posts what was clicked, what was under the pointer, the target's box, the sticky header's bottom edge and all the
/// samples to /report; the page then shows "reported" in #status (the workflow waits for it, so the report arrives
/// before a background browser closes). The first scroll of a page is announced to /event (for interruption timing).
/// Pages: long (fixed header, near/mid/far targets, ?start=N opens scrolled down), nested (a scroll box with its own
/// sticky header inside a scrollable page), insert (content inserted and lazy blocks growing above the target while
/// scrolling, sticky header), moving (the target moves while the page scrolls), infinite (a virtual, infinitely loading
/// list: the target row exists only after loading and only near the view), inview (the target is already in view).
/// </summary>
internal sealed class ScrollFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    public readonly ConcurrentQueue<string> Reports = new();
    public readonly ConcurrentQueue<string> Events = new();

    public ScrollFixtureSite()
    {
        _listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }

    public void Clear() { while (Reports.TryDequeue(out _)) { } while (Events.TryDequeue(out _)) { } }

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
            var head = new StringBuilder(); var b = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, _stop.Token) == 0) return; head.Append((char)b[0]); }
            var lines = head.ToString().Split("\r\n");
            var path = lines[0].Split(' ')[1].Split('?')[0];
            var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl ? int.Parse(cl[15..].Trim()) : 0;
            var body = new byte[Math.Min(length, 4 * 1024 * 1024)];
            var read = 0; while (read < body.Length) { var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token); if (n == 0) break; read += n; }
            async Task Send(string type, string content)
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
            switch (path)
            {
                case "/report": Reports.Enqueue(Encoding.UTF8.GetString(body, 0, read)); await Send("text/plain", "ok"); break;
                case "/event": Events.Enqueue(Encoding.UTF8.GetString(body, 0, read)); await Send("text/plain", "ok"); break;
                default: await Send("text/html; charset=utf-8", Page(path.Trim('/'))); break;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private const string Header = "<header id=\"hdr\" style=\"position:{0};top:0;left:0;right:0;height:{1}px;background:#234;color:#fff;z-index:10;display:flex;align-items:center;gap:12px;padding:0 12px;box-sizing:border-box\"><b>Scroll fixture</b><button id=\"decoy\">Header button</button></header>";
    private const string Status = "<div id=\"status\" style=\"position:fixed;right:0;bottom:0;width:110px;height:20px;font:11px sans-serif;background:#eee;z-index:11\">ready</div>";
    private static string Button(string id, string text, string style = "") => $"<button id=\"{id}\" style=\"display:block;height:40px;width:220px;margin-left:40px;{style}\">{text}</button>";
    private static string Gap(int px, string text = "") => $"<div style=\"height:{px}px;background:linear-gradient(#fafafa,#e8eef6);border-bottom:1px dashed #ccc\">{text}</div>";

    // Installed at the end of each page, after a page's own start position, so the first sample is where the run starts.
    private const string Sampler = """
<script>
(() => {
  const s = [], box = () => document.getElementById('box'), status = document.getElementById('status');
  let last = '', announced = false;
  function sample() {
    const y = Math.round((document.scrollingElement || document.documentElement).scrollTop * 10) / 10;
    const b = box() ? Math.round(box().scrollTop * 10) / 10 : 0;
    const key = y + ',' + b;
    if (key === last) return;
    last = key;
    s.push([Math.round(performance.now() * 10) / 10, y, b]);
  }
  sample();
  addEventListener('scroll', () => {
    sample();
    if (!announced) { announced = true; fetch('/event', { method: 'POST', body: JSON.stringify({ type: 'scrolling', page: location.pathname, at: performance.now() }) }).catch(() => {}); }
  }, true);
  (function frame() { sample(); requestAnimationFrame(frame); })();
  setInterval(sample, 5);
  window.__samples = s;
  document.addEventListener('click', e => {
    sample();
    const t = e.target.closest('[id]'), r = t ? t.getBoundingClientRect() : null;
    const hdr = document.getElementById('hdr'), lh = document.getElementById('boxhdr'), hit = document.elementFromPoint(e.clientX, e.clientY);
    const report = { page: location.pathname + location.search, id: t ? t.id : '', hit: hit && hit.closest('[id]') ? hit.closest('[id]').id : '', trusted: e.isTrusted,
      x: e.clientX, y: e.clientY, rect: r ? [r.left, r.top, r.right, r.bottom] : null, header: hdr ? hdr.getBoundingClientRect().bottom : 0,
      listHeader: lh ? lh.getBoundingClientRect().bottom : 0, box: box() ? [box().getBoundingClientRect().top, box().getBoundingClientRect().bottom] : null,
      vh: innerHeight, at: performance.now(), samples: s.slice() };
    fetch('/report', { method: 'POST', body: JSON.stringify(report) }).then(() => { status.textContent = 'reported ' + report.id; }).catch(() => { status.textContent = 'report failed'; });
  }, true);
})();
</script>
""";

    private static string Page(string name)
    {
        var body = name switch
        {
            // Fixed header 64 px; near (in view), mid (about 1,400 px down), far (about 4,250 px down). ?start=N opens at N.
            "long" => string.Format(Header, "fixed", 64) + Gap(364) + Button("near", "Near") + Gap(1000) + Button("mid", "Mid") + Gap(2800) + Button("far", "Far") + Gap(3000)
                + "<script>{ const st = +new URLSearchParams(location.search).get('start'); if (st) (document.scrollingElement || document.documentElement).scrollTop = st; }</script>",
            // The page scrolls too (a long tail), but the target is inside the box, which is fully in view: only the box moves.
            "nested" => string.Format(Header, "sticky", 56) + Gap(40)
                + "<div id=\"box\" style=\"height:360px;overflow:auto;border:1px solid #888;margin:0 20px;position:relative\">"
                + "<div id=\"boxhdr\" style=\"position:sticky;top:0;height:40px;background:#ccc;z-index:2\">Sticky list header</div>"
                + Gap(2400, "list") + Button("deep", "Deep in the box") + Gap(1200) + "</div>" + Gap(1600, "page tail"),
            // While the page scrolls: a 700 px block is inserted above the target, and lazy blocks grow (0 → 300 px) as
            // they come near the view, all below the view, so the target keeps moving further down.
            "insert" => string.Format(Header, "sticky", 60) + "<div id=\"feed\">" + Gap(600, "1") + Gap(600, "2") + Gap(600, "3")
                + "<div class=\"lazy\" data-h=\"300\" style=\"height:0;background:#cde\"></div>" + Gap(600, "4") + "<div class=\"lazy\" data-h=\"300\" style=\"height:0;background:#cde\"></div>"
                + Gap(600, "5") + "<div id=\"slot\"></div></div>" + Button("after", "After the feed") + Gap(1500)
                + "<script>{ const io = new IntersectionObserver(es => es.forEach(e => { if (e.isIntersecting) { e.target.style.height = e.target.dataset.h + 'px'; io.unobserve(e.target); } }), { rootMargin: '0px 0px 300px 0px' });"
                + " document.querySelectorAll('.lazy').forEach(l => io.observe(l));"
                + " let once = false; addEventListener('scroll', () => { if (once) return; once = true; setTimeout(() => { const d = document.createElement('div'); d.style.cssText = 'height:700px;background:#fde'; d.textContent = 'Inserted while scrolling'; document.getElementById('slot').appendChild(d); }, 150); }); }</script>",
            // The target slides 500 px further down during the first 450 ms of scrolling.
            "moving" => string.Format(Header, "sticky", 60) + Gap(1800) + Button("mover", "Moving target", "position:relative;top:0") + Gap(2500)
                + "<script>{ let started = 0; const m = document.getElementById('mover'); const tick = () => { const p = Math.min(1, (performance.now() - started) / 450); m.style.top = (500 * p) + 'px'; if (p >= 1) clearInterval(timer); }; let timer = 0;"
                + " addEventListener('scroll', () => { if (started) return; started = performance.now(); timer = setInterval(tick, 16); tick(); }); }</script>",
            // A virtual list (only rows near the view exist) that loads 30 more rows when the view nears its end (150 ms).
            "infinite" => string.Format(Header, "sticky", 50) + "<div id=\"list\" style=\"position:relative\"></div><div style=\"height:60px\">Loading…</div>"
                + "<script>{ const H = 40, list = document.getElementById('list'); let count = 40, loading = false;"
                + " function render() { list.style.height = (count * H) + 'px'; const top = list.getBoundingClientRect().top + scrollY;"
                + "  const from = Math.max(0, Math.floor((scrollY - top - 600) / H)), to = Math.min(count, Math.ceil((scrollY - top + innerHeight + 600) / H));"
                + "  for (const el of Array.from(list.children)) { const i = +el.dataset.i; if (i < from || i >= to) el.remove(); }"
                + "  for (let i = from; i < to; i++) if (!document.getElementById('row-' + i)) { const b = document.createElement('button'); b.id = 'row-' + i; b.dataset.i = i; b.textContent = 'Row ' + i; b.style.cssText = 'position:absolute;left:40px;top:' + (i * H) + 'px;height:36px;width:300px'; list.appendChild(b); }"
                + "  if (!loading && count < 220 && scrollY + innerHeight > top + count * H - 300) { loading = true; setTimeout(() => { count += 30; loading = false; render(); }, 150); } }"
                + " addEventListener('scroll', render); addEventListener('resize', render); render(); }</script>",
            "inview" => string.Format(Header, "sticky", 60) + Gap(200) + Button("here", "Already here") + Gap(3000),
            // The long page inside a same-origin frame: the frame's own document must glide (its sampler reports).
            "framed" => "<h2 style=\"margin:8px\">Framed</h2><iframe id=\"inner\" src=\"/long\" style=\"width:1000px;height:600px;border:1px solid #888\"></iframe>",
            _ => "<p>Unknown page</p>",
        };
        return "<!doctype html><html><head><meta charset=\"utf-8\"><title>Scroll fixture</title></head><body style=\"margin:0;font:16px sans-serif\">"
            + body + Status + Sampler + "</body></html>";
    }

    public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch { } }
}
