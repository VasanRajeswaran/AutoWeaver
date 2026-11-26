using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Checks only: a deterministic local website (loopback, random port) that produces every network and console
/// situation Network &amp; Console Intelligence must tell apart: validation errors (422), rate limits (429 with
/// Retry-After), HTTP 200 carrying an application error, GraphQL errors, transport failures, redirects, slow requests,
/// constant polling, server-sent events, a WebSocket, console noise, script errors, unhandled rejections and secrets in
/// URLs and console text. Each button's effect is shown in #result, so checks verify the page's outcome too.
/// The action-safety pages (/safety?mode=…) place orders in ways a plain HTTP observer misses: over a WebSocket, from
/// a popup window seconds later, through an endpoint named like a sign-in one (/session/confirm), with no request at
/// all during the click (a delayed image), and from a frame of another website. <see cref="Orders"/> counts each order
/// the server received; <see cref="SocketMessages"/> counts every message a page sent over the order socket.
/// </summary>
internal sealed class ObservationFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    public int ClosedPort { get; }
    public readonly ConcurrentQueue<string> Log = new();
    public int Polls;
    private int _orders, _socketMessages;
    public int Orders => Volatile.Read(ref _orders);
    public int SocketMessages => Volatile.Read(ref _socketMessages);
    public void ResetOrders() { Interlocked.Exchange(ref _orders, 0); Interlocked.Exchange(ref _socketMessages, 0); }
    /// <summary>The same site under another name (localhost instead of 127.0.0.1): another website for the browser.</summary>
    public string OtherSiteUrl => Url.Replace("127.0.0.1", "localhost");

    private string SafetyPage(string mode) => $$"""
        <!doctype html><html><head><title>Action safety fixture</title><meta charset="utf-8"></head><body>
        <h1>Checkout</h1><div id="status">{{(mode is "ws" or "frame" ? "Connecting" : "Ready")}}</div>
        {{mode switch
        {
            "ws" => "<button id=\"send\">Send</button>",
            "popup" => "<button id=\"open\">Continue</button>",
            "confirm" => "<button id=\"go\">Continue</button>",
            "silent" => "<button id=\"place\">Place order</button>",
            "frame" => $"<button id=\"go\">Continue</button><iframe id=\"pay\" src=\"{OtherSiteUrl}safety-frame\" style=\"width:300px;height:120px\"></iframe>",
            _ => ""
        }}}
        <script>
        const status = t => document.getElementById('status').textContent = t;
        const mode = {{System.Text.Json.JsonSerializer.Serialize(mode)}};
        if (mode === 'ws') {
          // The order goes only over the WebSocket; the socket also sends a small heartbeat.
          const ws = new WebSocket('ws://' + location.host + '/safety-ws');
          ws.onopen = () => { status('Ready'); setInterval(() => { try { ws.send('2'); } catch (e) {} }, 700); };
          ws.onmessage = e => { if (e.data === 'accepted') status('Sent'); };
          document.getElementById('send').onclick = () => ws.send(JSON.stringify({ order: { item: 'kettle', quantity: 1, note: 'over the socket only' } }));
        }
        if (mode === 'popup') document.getElementById('open').onclick = () => { window.open('/safety-popup', 'order', 'width=420,height=320'); status('Opened'); };
        if (mode === 'confirm') document.getElementById('go').onclick = () => fetch('/session/confirm', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"order":1}' }).then(() => status('Confirmed'));
        if (mode === 'silent') document.getElementById('place').onclick = () => { status('Processing'); setTimeout(() => { new Image().src = '/pixel.gif?o=' + Date.now(); }, 3500); };
        // Ready only once the payment frame is: it loads more slowly than the page (another website).
        if (mode === 'frame') addEventListener('message', e => { if (e.data === 'frame ready') status('Ready'); });
        if (mode === 'frame') document.getElementById('go').onclick = () => { document.getElementById('pay').contentWindow.postMessage('order', '*'); status('Sent to the frame'); };
        </script></body></html>
        """;
    public ObservationFixtureSite()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); ClosedPort = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        _listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private string Page => $$"""
        <!doctype html><html><head><title>Observation fixture</title><meta charset="utf-8"></head><body>
        <h1>Orders</h1>
        <label>Email <input id="email" value=""></label>
        <button id="save-invalid">Save (invalid)</button>
        <button id="save-ok">Save</button>
        <button id="pay">Pay</button>
        <button id="graphql">Load profile</button>
        <button id="rate">Refresh prices</button>
        <button id="down">Load partner data</button>
        <button id="slow">Slow report</button>
        <button id="nothing">Does nothing</button>
        <button id="noise">Noise</button>
        <button id="crash">Crash</button>
        <button id="reject">Reject</button>
        <a id="redirect" href="/r1?ref=menu">Open report</a>
        <div id="result"></div><div id="live"></div><div id="socket"></div>
        <script>
        const show = t => document.getElementById('result').textContent = t;
        const json = (url, body) => fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(async r => [r.status, await r.json()]);
        document.getElementById('save-invalid').onclick = () => json('/api/save', { email: '' }).then(([s, j]) => show(s === 200 ? 'Saved' : 'Error: ' + j.error.message));
        document.getElementById('save-ok').onclick = () => json('/api/save', { email: 'buyer@example.com' }).then(([s, j]) => show(s === 200 ? 'Saved order ' + j.id : 'Error'));
        document.getElementById('pay').onclick = () => json('/api/pay', { amount: 5 }).then(([s, j]) => show(j.success ? 'Paid' : 'Payment failed: ' + j.message));
        document.getElementById('graphql').onclick = () => json('/graphql', { query: '{ me { name } }' }).then(([s, j]) => show(j.errors ? 'Profile error' : 'Profile ' + j.data.me.name));
        document.getElementById('rate').onclick = () => fetch('/api/rate').then(r => show('Prices: HTTP ' + r.status));
        document.getElementById('down').onclick = () => fetch('http://127.0.0.1:{{ClosedPort}}/partner').then(() => show('Partner ok')).catch(() => show('Partner unavailable'));
        document.getElementById('slow').onclick = () => fetch('/api/slow').then(r => r.text()).then(t => show(t));
        document.getElementById('nothing').onclick = () => {};
        document.getElementById('noise').onclick = () => { console.warn('analytics: third-party beacon slow'); console.info('widget loaded'); console.error('Login failed for token=SECRETTOKEN0123456789 user buyer@example.com'); show('noise'); };
        document.getElementById('crash').onclick = () => { setTimeout(() => { undefined.id; }, 0); show('crash'); };
        document.getElementById('reject').onclick = () => { Promise.reject(new Error('Order service rejected the request')); show('reject'); };
        setInterval(() => fetch('/api/poll?ts=' + Date.now()), 400);
        try { const es = new EventSource('/sse'); es.onmessage = e => document.getElementById('live').textContent = e.data; } catch (e) {}
        try { const ws = new WebSocket('ws://' + location.host + '/ws'); ws.onmessage = e => document.getElementById('socket').textContent = e.data; } catch (e) {}
        </script></body></html>
        """;

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder(); var b = new byte[1];
            using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                headTimeout.CancelAfter(15000);
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, headTimeout.Token) == 0) return; head.Append((char)b[0]); }
            }
            var lines = head.ToString().Split("\r\n");
            var parts = lines[0].Split(' '); var method = parts[0]; var target = parts[1]; var path = target.Split('?')[0];
            var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
            var length = headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0;
            var body = new byte[length]; var read = 0;
            while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token); if (n == 0) break; read += n; }
            var text = Encoding.UTF8.GetString(body);
            if (path != "/api/poll") Log.Enqueue(method + " " + target);
            else Interlocked.Increment(ref Polls);
            async Task Send(int status, string reason, string type, string content, string extra = "")
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token); await stream.WriteAsync(bytes, _stop.Token);
            }
            switch (path)
            {
                case "/": case "/net": await Send(200, "OK", "text/html; charset=utf-8", Page); break;
                case "/safety": await Send(200, "OK", "text/html; charset=utf-8", SafetyPage(target.Contains("mode=") ? target[(target.IndexOf("mode=") + 5)..].Split('&')[0] : "")); break;
                // The popup: it sends the order on its own, 3.5 s after it opened (after the click's settle window).
                case "/safety-popup": await Send(200, "OK", "text/html; charset=utf-8", "<!doctype html><html><body><h1>Order window</h1><script>setTimeout(() => fetch('/api/popup-order', { method: 'POST', body: '{\"item\":1}' }).then(() => document.title = 'Ordered'), 3500);</script></body></html>"); break;
                // A frame of another website (a payment form): it orders when the page asks it to.
                case "/safety-frame": await Send(200, "OK", "text/html; charset=utf-8", "<!doctype html><html><body>Payment frame<script>addEventListener('message', () => fetch('/api/frame-order', { method: 'POST', body: '{\"item\":1}' }).then(r => parent.postMessage('frame order answered ' + r.status, '*'))); parent.postMessage('frame ready', '*');</script></body></html>"); break;
                case "/api/popup-order": case "/session/confirm": case "/api/frame-order":
                    if (method == "POST") Interlocked.Increment(ref _orders);
                    await Send(200, "OK", "application/json", """{"ok":true}""", "Access-Control-Allow-Origin: *\r\n"); break;
                case "/pixel.gif": Interlocked.Increment(ref _orders); await Send(200, "OK", "image/gif", "GIF89a"); break;
                case "/safety-ws":
                    {
                        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);
                        await ServeOrderSocketAsync(stream);
                        break;
                    }
                case "/api/save":
                    if (text.Contains("\"email\":\"\"")) await Send(422, "Unprocessable Entity", "application/json", """{"error":{"message":"Email is required","field":"email"}}""");
                    else await Send(200, "OK", "application/json", """{"ok":true,"id":481}""");
                    break;
                case "/api/pay": await Send(200, "OK", "application/json", """{"success":false,"message":"Card declined"}"""); break;
                case "/graphql": await Send(200, "OK", "application/json", """{"data":null,"errors":[{"message":"Not authorised to view profile"}]}"""); break;
                case "/api/rate": await Send(429, "Too Many Requests", "application/json", """{"error":"slow down"}""", "Retry-After: 3\r\n"); break;
                case "/api/slow": await Task.Delay(2000, _stop.Token); await Send(200, "OK", "text/plain", "Report ready"); break;
                case "/api/poll": await Send(200, "OK", "application/json", """{"messages":0}"""); break;
                case "/r1": await Send(302, "Found", "text/plain", "", "Location: /r2\r\n"); break;
                case "/r2": await Send(302, "Found", "text/plain", "", "Location: /final?token=REDIRECTSECRET0123456789&report=7\r\n"); break;
                case "/final": await Send(200, "OK", "text/html; charset=utf-8", "<!doctype html><html><head><title>Report 7</title></head><body><h1 id='report'>Monthly report</h1></body></html>"); break;
                case "/sse":
                    {
                        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: keep-alive\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                        for (var i = 1; !_stop.IsCancellationRequested && i < 600; i++) { await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: tick {i}\n\n"), _stop.Token); await Task.Delay(1000, _stop.Token); }
                        break;
                    }
                case "/ws":
                    {
                        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);
                        var message = Encoding.UTF8.GetBytes("connected");
                        await stream.WriteAsync(new byte[] { 0x81, (byte)message.Length }.Concat(message).ToArray(), _stop.Token);
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        break;
                    }
                default: await Send(404, "Not Found", "text/plain", "Not found"); break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>Reads the page's (masked) frames: an order message is counted and answered "accepted"; "2" is the heartbeat.</summary>
    private async Task ServeOrderSocketAsync(NetworkStream stream)
    {
        async Task<byte[]?> Read(int n)
        {
            var buffer = new byte[n]; var read = 0;
            while (read < n) { var got = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token); if (got == 0) return null; read += got; }
            return buffer;
        }
        while (!_stop.IsCancellationRequested)
        {
            if (await Read(2) is not { } head) return;
            var opcode = head[0] & 0x0F; long length = head[1] & 0x7F; var masked = (head[1] & 0x80) != 0;
            if (length == 126) { if (await Read(2) is not { } l) return; length = (l[0] << 8) | l[1]; }
            else if (length == 127) { if (await Read(8) is not { } l) return; length = 0; foreach (var x in l) length = (length << 8) | x; }
            if (length > 1 << 20) return;
            var mask = masked ? await Read(4) : null;
            if (masked && mask == null) return;
            if (await Read((int)length) is not { } payload) return;
            if (mask != null) for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
            if (opcode == 8) return;
            if (opcode == 9) { await stream.WriteAsync(new byte[] { 0x8A, 0 }, _stop.Token); continue; }
            if (opcode != 1) continue;
            Interlocked.Increment(ref _socketMessages);
            var text = Encoding.UTF8.GetString(payload);
            if (!text.StartsWith("{\"order\"", StringComparison.Ordinal)) continue;
            Interlocked.Increment(ref _orders);
            var answer = Encoding.UTF8.GetBytes("accepted");
            await stream.WriteAsync(new byte[] { 0x81, (byte)answer.Length }.Concat(answer).ToArray(), _stop.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        try { await _accept; } catch { }
    }
}
