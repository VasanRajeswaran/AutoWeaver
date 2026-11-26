using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services.Navigation;

/// <summary>
/// Checks only: a loopback report website whose links change between visits (dynamic navigation). Version 1 links
/// "Monthly Sales" to /reports/view?id=48291 with a session value; version 2 regenerates the link to id=93817 with a
/// new session value (the same report); the negative version links "Monthly Sales" to id=93817, which shows another
/// report. Each report page has an Export button whose JSON response names the report actually exported.
/// </summary>
internal sealed class NavigationFixtureSite : IAsyncDisposable
{
    public enum Version { One, Two, Negative, PathIds, SignInRedirect }
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    public volatile Version Mode = Version.One;
    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Exports = new();
    private static readonly Dictionary<string, string> Reports = new() { ["48291"] = "Monthly Sales", ["93817"] = "Monthly Sales", ["11111"] = "Quarterly Costs" };

    public NavigationFixtureSite()
    {
        _listener.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private string ReportFor(string id) => Mode == Version.Negative && id == "93817" ? "Quarterly Costs" : Reports.GetValueOrDefault(id, "Unknown report");

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder(); var b = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, _stop.Token) == 0) return; head.Append((char)b[0]); }
            var lines = head.ToString().Split("\r\n");
            var target = lines[0].Split(' ')[1];
            var path = target.Split('?')[0];
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            string Param(string name) => query.Split('&').Select(p => p.Split('=')).FirstOrDefault(p => p[0] == name) is { Length: 2 } kv ? Uri.UnescapeDataString(kv[1]) : "";
            var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl ? int.Parse(cl[15..].Trim()) : 0;
            if (length > 0) { var body = new byte[length]; var read = 0; while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token); if (n == 0) break; read += n; } }
            async Task Send(int status, string type, string content, string extra = "")
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Found")}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n"), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
            var session = Guid.NewGuid().ToString("N");
            string Link(string id) => Mode == Version.PathIds ? $"/reports/{id}/view" : $"/reports/view?id={id}&amp;session={session}";
            switch (path)
            {
                case "/reports":
                    var monthly = Mode == Version.One ? "48291" : "93817";
                    await Send(200, "text/html; charset=utf-8", $"<!doctype html><html><head><title>Reports</title></head><body><h1>Reports</h1><ul>"
                        + $"<li><a href=\"{Link(monthly)}\">Monthly Sales</a></li><li><a href=\"{Link("11111")}\">Quarterly Costs</a></li></ul></body></html>");
                    break;
                case "/reports/view":
                    if (Mode == Version.SignInRedirect) { await Send(302, "text/plain", "", "Location: /login?next=%2Freports\r\n"); break; }
                    await Send(200, "text/html; charset=utf-8", ReportPage(Param("id")));
                    break;
                case var p when p.StartsWith("/reports/", StringComparison.Ordinal) && p.EndsWith("/view", StringComparison.Ordinal):
                    await Send(200, "text/html; charset=utf-8", ReportPage(p.Split('/')[2]));
                    break;
                case "/login":
                    await Send(200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Sign in</title></head><body><h1>Sign in</h1><button id='export'>Export</button></body></html>");
                    break;
                case "/api/export":
                    var name = ReportFor(Param("id"));
                    Exports.Enqueue(name);
                    await Send(200, "application/json", $"{{\"ok\":true,\"report\":\"{name}\"}}");
                    break;
                default: await Send(404, "text/plain", "Not found"); break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException or SocketException or ObjectDisposedException) { }
    }

    private string ReportPage(string id)
    {
        var name = ReportFor(id);
        return $"<!doctype html><html><head><title>{name} · Reports</title></head><body><h1>{name}</h1><p>Report {id}</p>"
            + $"<button id=\"export\">Export</button><div id=\"result\"></div><script>document.getElementById('export').onclick = () => fetch('/api/export?id={id}', {{ method: 'POST' }}).then(r => r.json()).then(j => document.getElementById('result').textContent = 'Exported ' + j.report);</script></body></html>";
    }

    public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch { } }
}
