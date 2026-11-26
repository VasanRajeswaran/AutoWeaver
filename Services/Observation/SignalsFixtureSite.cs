using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Checks only: a loopback website (random port) for recording signals. The page polls in the background (every
/// 400 ms), its Save button posts the settings with fetch (answered after <see cref="SaveDelayMs"/>) and also reports
/// to an analytics endpoint of another website, its Load report button sends an XMLHttpRequest the server refuses
/// (503), and its form posts and is redirected (303) to a confirmation page whose address carries a token.
/// <see cref="Mode"/> changes what Save does for replays: "ok", "silent" (the page shows "Saved" but sends nothing) and
/// "error" (the server answers 500).
/// </summary>
internal sealed class SignalsFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    /// <summary>The same server under another name: another website for the browser (the analytics endpoint).</summary>
    public string OtherSiteUrl => Url.Replace("127.0.0.1", "localhost");
    public volatile string Mode = "ok";
    public int SaveDelayMs = 1500;
    private int _saves, _polls, _submits;
    public int Saves => Volatile.Read(ref _saves);
    public int Polls => Volatile.Read(ref _polls);
    public int Submits => Volatile.Read(ref _submits);

    public SignalsFixtureSite()
    {
        _listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }

    private string Page => $$"""
        <!doctype html><html><head><title>Settings</title><meta charset="utf-8"></head><body>
        <h1>Settings</h1>
        <label>Name <input id="name" value="Ann"></label>
        <button id="save" style="margin:8px">Save</button>
        <button id="load" style="margin:8px">Load report</button>
        <form id="f" method="post" action="/submit"><input type="hidden" name="q" value="1"><button id="submit" type="submit" style="margin:8px">Submit</button></form>
        <div id="result"></div>
        <script>
        const mode = {{System.Text.Json.JsonSerializer.Serialize(Mode)}};
        const show = t => document.getElementById('result').textContent = t;
        setInterval(() => fetch('/api/poll?ts=' + Date.now()).catch(() => {}), 400);
        document.getElementById('save').onclick = () => {
          fetch('{{OtherSiteUrl}}collect?v=1&cid=5521', { method: 'POST', mode: 'no-cors', body: 'event=save' }).catch(() => {});
          if (mode === 'silent') { show('Saved'); return; }
          show('Saving');
          fetch('/api/settings/7?draft=SECRETDRAFT0123456789', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: document.getElementById('name').value }) })
            .then(r => show(r.ok ? 'Saved' : 'Save failed ' + r.status)).catch(() => show('Save failed'));
        };
        document.getElementById('load').onclick = () => { const x = new XMLHttpRequest(); x.open('GET', '/api/report/12345?user=ann'); x.onloadend = () => show('Report ' + x.status); x.send(); };
        </script></body></html>
        """;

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
            using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                headTimeout.CancelAfter(15000);
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, headTimeout.Token) == 0) return; head.Append((char)b[0]); }
            }
            var lines = head.ToString().Split("\r\n");
            var parts = lines[0].Split(' '); var method = parts[0]; var path = parts[1].Split('?')[0];
            var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
            var length = headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0;
            var body = new byte[Math.Min(length, 65536)]; var read = 0;
            while (read < body.Length) { var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token); if (n == 0) break; read += n; }
            async Task Send(int status, string reason, string type, string content, string extra = "")
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token); await stream.WriteAsync(bytes, _stop.Token);
            }
            switch (path)
            {
                case "/": case "/app": await Send(200, "OK", "text/html; charset=utf-8", Page); break;
                case "/api/poll": Interlocked.Increment(ref _polls); await Send(200, "OK", "application/json", """{"messages":0}"""); break;
                case "/api/settings/7" when method == "POST":
                    Interlocked.Increment(ref _saves);
                    await Task.Delay(SaveDelayMs, _stop.Token);
                    if (Mode == "error") await Send(500, "Internal Server Error", "application/json", """{"error":"database unavailable"}""");
                    else await Send(200, "OK", "application/json", """{"ok":true}""");
                    break;
                case "/api/report/12345": await Send(503, "Service Unavailable", "text/plain", "busy"); break;
                case "/collect": await Send(204, "No Content", "text/plain", ""); break;
                case "/submit" when method == "POST":
                    Interlocked.Increment(ref _submits);
                    await Send(303, "See Other", "text/plain", "", "Location: /done?token=SECRETTOKEN0123456789&ref=menu\r\n"); break;
                case "/done": await Send(200, "OK", "text/html; charset=utf-8", "<!doctype html><html><head><title>Done</title></head><body><h1 id=\"done\">Settings submitted</h1></body></html>"); break;
                default: await Send(404, "Not Found", "text/plain", "Not found"); break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException or SocketException or ObjectDisposedException or FormatException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        try { await _accept; } catch { }
    }
}
