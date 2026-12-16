using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Opt-in local API fixtures in the real WebView2 runtime. Never moves the Windows cursor.</summary>
public static class ApiIntegrationChecks
{
    private const string Page = "https://practice.autoweaver.local/index.html";
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        using var fixture = new EndpointFixture();
        var logs = new List<string>();
        void Log(string message) => logs.Add(message);
        engine.Log += Log;
        WorkflowStep Api(string kind, string selector, string path) => new()
        {
            Kind = kind, Label = "API integration " + kind, Selector = selector, ApiEndpoint = fixture.Url + path,
            Url = Page, DelayMs = 0, TimeoutMs = 4000
        };
        Workflow Flow(params WorkflowStep[] steps) => new() { Name = "Local API check", StartUrl = Page, Steps = new ObservableCollection<WorkflowStep>(steps) };
        ReplayOptions Options(int repeats = 1) => new() { Speed = 4, RepeatCount = repeats, UseWindowsCursor = false };
        async Task<string?> Field(string selector) => JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync($"document.querySelector({JsonSerializer.Serialize(selector)}).value"));
        async Task<string> Fail(WorkflowStep step)
        {
            try { await engine.ReplayAsync(Flow(step), Options(), CancellationToken.None); }
            catch (InvalidOperationException ex) { return ex.Message; }
            catch (TimeoutException ex) { return ex.Message; }
            throw new InvalidOperationException("API SELF TEST: Expected a failed API step.");
        }
        try
        {
            await engine.NavigateAsync(Page);
            engine.BlockWorkflowTraffic();
            try
            {
                Check(engine.Proxy.Mode == BrowserProxyMode.Blocked, "Preparation must immediately block the proxy.");
                engine.Proxy.UseDirect(); // Transport ready, but verification has not released the page.
                try { await engine.NavigateAsync(fixture.Url + "/guard", timeoutMs: 300); }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { }
                Check(fixture.Count("/guard") == 0, "Page navigation escaped before verification.");
            }
            finally { engine.ReleaseWorkflowTraffic(); engine.Proxy.UseDirect(); }
            await engine.NavigateAsync(fixture.Url + "/guard");
            Check(fixture.Count("/guard") == 1, "Page traffic did not resume after releasing the guard.");
            await engine.NavigateAsync(Page);
            // Inspect mismatches using local values only; no returned text leaves the bridge.
            foreach (var item in new[] { (Actual: "", Expected: "Sample", Reason: "empty"),
                (Actual: "Sample", Expected: "Sample\r\n", Reason: "line-breaks"),
                (Actual: "Sample", Expected: " Sample ", Reason: "whitespace"),
                (Actual: "Changed", Expected: "Sample", Reason: "different") })
            {
                await engine.ExecuteScriptAsync($"document.querySelector('#name').value={JsonSerializer.Serialize(item.Actual)}");
                var observation = await engine.ExecuteScriptAsync($"window.__autoweaver.verify('#name','value',{JsonSerializer.Serialize(item.Expected)})");
                using var parsed = JsonDocument.Parse(observation);
                Check(parsed.RootElement.GetProperty("reason").GetString() == item.Reason, "Wrong mismatch diagnosis.");
                Check(!parsed.RootElement.GetProperty("matches").GetBoolean(), "Mismatch must not pass verification.");
                Check(!observation.Contains("Sample") && !observation.Contains("Changed"), "Diagnostics exposed field text.");
            }
            engine.DesktopAvailable = false;
            try
            {
                await engine.ReplayAsync(Flow(new WorkflowStep { Kind = "fill", Selector = "#name", Value = "Browser input", DelayMs = 0 }),
                    new ReplayOptions { UseWindowsCursor = true, AdaptiveInput = true, Speed = 4 }, CancellationToken.None);
                Check(await Field("#name") == "Browser input" && !engine.IsPaused, "Automatic input paused without a desktop.");
            }
            finally { engine.DesktopAvailable = true; }
            await engine.ExecuteScriptAsync("document.querySelector('#name').addEventListener('input', function clearOnce(){ this.removeEventListener('input', clearOnce); this.value=''; });");
            var retryFill = Api("fill", "#name", "/retry-same-value"); retryFill.TimeoutMs = 500;
            await engine.ReplayAsync(Flow(retryFill), Options(), CancellationToken.None);
            Check(fixture.Count("/retry-same-value") == 1, "Retry fetched a different API value.");
            Check(!string.IsNullOrWhiteSpace(await Field("#name")), "Retry did not restore the cached API value.");

            await engine.ExecuteScriptAsync("window.__rejectFill=()=>document.querySelector('#name').value=''; document.querySelector('#name').addEventListener('input',window.__rejectFill);");
            try
            {
                var rejected = Api("fill", "#name", "/reject-cached"); rejected.TimeoutMs = 300;
                var failed = false;
                try { await engine.ReplayAsync(Flow(rejected, Api("fill", "#email", "/must-not-follow-retry")), Options(), CancellationToken.None); }
                catch (InvalidOperationException ex) { failed = ex.Message.Contains("API fill verification failed", StringComparison.Ordinal); }
                Check(failed && fixture.Count("/reject-cached") == 1 && fixture.Count("/must-not-follow-retry") == 0,
                    "Rejected API field was refetched or the next step ran.");
            }
            finally { await engine.ExecuteScriptAsync("document.querySelector('#name').removeEventListener('input',window.__rejectFill);"); }

            var fill = Api("fill", "#name", "/next");
            await engine.ReplayAsync(Flow(fill), Options(2), CancellationToken.None);
            Check(fixture.Count("/next") == 2, "Every repeated fill must make exactly one fresh request.");
            Check(await Field("#name") == "fetched-2 {{literal}}", "API response must remain literal and use the latest response.");
            Check(fill.Value.Length == 0 && !JsonSerializer.Serialize(fill).Contains("fetched-"), "API response entered the saved workflow step.");

            await engine.ReplayAsync(Flow(Api("fill", "#name", "/newline")), Options(), CancellationToken.None);
            Check(await Field("#name") == " Sample ", "Single-line API input must remove CRLF, preserve spaces, and pass verification.");
            Check(fixture.Count("/newline") == 1, "Normalization must not refetch the endpoint.");
            await engine.ExecuteScriptAsync("document.querySelector('#name').value='fetched-2 {{literal}}';");
            await engine.ExecuteScriptAsync("document.querySelector('#name').focus(); document.querySelector('#name').setSelectionRange(3,3);");
            var type = Api("type", "#name", "/append");
            await engine.ReplayAsync(Flow(type), Options(), CancellationToken.None);
            Check(await Field("#name") == "fet + tailched-2 {{literal}}", "Insert text must preserve the field contents and existing caret.");

            await engine.ReplayAsync(Flow(Api("key", "#email", "/letter")), Options(), CancellationToken.None);
            Check(await Field("#email") == "a", "A single-character API key must insert its character.");

            await engine.ExecuteScriptAsync("window.__apiEnterCount=0; document.querySelector('#name').addEventListener('keydown', e => { if(e.key==='Enter'){ e.preventDefault(); window.__apiEnterCount++; } });");
            await engine.ReplayAsync(Flow(Api("key", "#name", "/key"), Api("select", "#role", "/select")), Options(), CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("window.__apiEnterCount") == "1", "Endpoint keyboard input did not reach the selected field.");
            Check(await Field("#role") == "saturn", "Endpoint selection did not select the returned option.");

            var secret = Api("fill", "#password", "/secret"); secret.Sensitive = true;
            await engine.ReplayAsync(Flow(secret), Options(), CancellationToken.None);
            Check(await Field("#password") == "runtime-only-api-secret", "Sensitive API field was not filled.");
            Check(secret.Value.Length == 0 && !JsonSerializer.Serialize(secret).Contains("runtime-only-api-secret"), "A sensitive API response persisted in the step.");

            await engine.ExecuteScriptAsync("document.querySelector('#name').value='keep-current-value';");
            var error = await Fail(Api("fill", "#name", "/failure"));
            Check(await Field("#name") == "keep-current-value", "An unsuccessful API request must not clear the current field.");
            Check(!error.Contains("never-log-http-response") && !logs.Any(line => line.Contains("never-log-http-response")), "API failure leaked its response body.");

            var unsupported = await Fail(Api("key", "#name", "/invalid-key"));
            Check(!unsupported.Contains("PrivateModifier") && !unsupported.Contains("PrivateKeyFragment"), "Invalid API keyboard input leaked part of its response.");
            Check(!logs.Any(line => line.Contains("runtime-only-api-secret") || line.Contains("fetched-2") || line.Contains("PrivateKeyFragment")), "API response leaked into run logs.");

            var missing = Api("fill", "#absent-api-field", "/missing"); missing.TimeoutMs = 150;
            await Fail(missing);
            Check(fixture.Count("/missing") == 0, "A missing target must fail before consuming an API value.");

            engine.Proxy.Block();
            try { await Fail(Api("fill", "#name", "/blocked")); }
            finally { engine.Proxy.UseDirect(); }
            Check(fixture.Count("/blocked") == 0, "API input bypassed the blocked browser connection.");

            // A required API failure must stop before later inputs or a submit click.
            await engine.ExecuteScriptAsync("window.apiSubmitCount=0; const submit=document.createElement('button'); submit.id='api-submit-check'; submit.textContent='Submit fixture'; submit.onclick=()=>window.apiSubmitCount++; document.body.prepend(submit);");
            foreach (var blocked in new[] { false, true })
            {
                var failed = Api("fill", "#name", blocked ? "/blocked-required" : "/failure");
                var later = Api("fill", "#name", "/must-not-fetch");
                var submit = new WorkflowStep { Kind = "click", Selector = "#api-submit-check", DelayMs = 0 };
                var rejected = false;
                if (blocked) engine.Proxy.Block();
                try { await engine.ReplayAsync(Flow(failed, later, submit), Options(), CancellationToken.None); }
                catch (InvalidOperationException) { rejected = true; }
                finally { engine.Proxy.UseDirect(); }
                Check(rejected && failed.Status == "Failed" && later.Status != "Passed" && submit.Status != "Passed"
                    && fixture.Count("/must-not-fetch") == 0 && await engine.ExecuteScriptAsync("window.apiSubmitCount") == "0",
                    "A failed required API input allowed a later input or submission.");
            }

            await CheckNativeContextMenuAsync(engine, browser);
        }
        finally { engine.Log -= Log; await engine.NavigateAsync(Page); }
    }

    private static async Task CheckNativeContextMenuAsync(BrowserAutomation engine, WebView2 browser)
    {
        var selected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var menuFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSelected(string target) => selected.TrySetResult(target);
        async void ChooseItem(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
        {
            using var deferral = args.GetDeferral();
            args.Handled = true; // Complete the native menu selection without displaying desktop UI.
            try
            {
                CoreWebView2ContextMenuItem? item = null;
                for (var attempt = 0; item == null && attempt < 100; attempt++)
                {
                    item = args.MenuItems.FirstOrDefault(candidate => candidate.Label == "Use API Value");
                    if (item == null) await Task.Delay(25);
                }
                Check(item != null, "The native WebView2 context menu did not contain the API command.");
                Check(args.MenuItems.Count > 2, "The API command removed normal browser context-menu entries.");
                args.SelectedCommandId = item!.CommandId;
                menuFinished.TrySetResult(true);
            }
            catch (Exception ex) { menuFinished.TrySetException(ex); }
        }
        engine.ApiElementRequested += OnSelected;
        browser.CoreWebView2.ContextMenuRequested += ChooseItem;
        try
        {
            await engine.ExecuteScriptAsync("document.querySelector('#password').value='never-copy-context-value';");
            using var target = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#password')"));
            var x = target.RootElement.GetProperty("x").GetDouble(); var y = target.RootElement.GetProperty("y").GetDouble();
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x, y, button = "right", buttons = type == "mousePressed" ? 2 : 0, clickCount = 1 }));
            await menuFinished.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var raw = await selected.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using var descriptor = JsonDocument.Parse(raw);
            Check(descriptor.RootElement.GetProperty("sensitive").GetBoolean(), "Native menu must preserve sensitivity metadata.");
            Check(!raw.Contains("never-copy-context-value") && !descriptor.RootElement.TryGetProperty("value", out _), "Context selection exposed the existing field value.");
        }
        finally
        {
            engine.ApiElementRequested -= OnSelected;
            browser.CoreWebView2.ContextMenuRequested -= ChooseItem;
        }
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("API SELF TEST: " + message); }

    private sealed class EndpointFixture : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();
        private readonly Task _accept;
        public string Url { get; }
        public EndpointFixture()
        {
            _listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = AcceptAsync();
        }
        public int Count(string path) => _counts.TryGetValue(path, out var count) ? count : 0;
        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _ = RespondAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); deadline.CancelAfter(5000);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                var path = request?.Split(' ')[1] ?? "/";
                while (await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { Length: > 0 }) { }
                var count = _counts.AddOrUpdate(path, 1, (_, previous) => previous + 1);
                var text = path switch
                {
                    "/next" => JsonSerializer.Serialize("fetched-" + count + " {{literal}}"),
                    "/newline" => " Sample \r\n",
                    "/append" => " + tail", "/key" => "Enter", "/letter" => "a", "/select" => "saturn",
                    "/secret" => "runtime-only-api-secret", "/failure" => "never-log-http-response",
                    "/invalid-key" => "PrivateModifier+PrivateKeyFragment", _ => "unexpected-value"
                };
                var body = Encoding.UTF8.GetBytes(text);
                var status = path == "/failure" ? "503 Service Unavailable" : "200 OK";
                var type = path == "/next" ? "application/json" : "text/plain";
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        public void Dispose() { _stop.Cancel(); _listener.Stop(); _stop.Dispose(); }
    }
}
