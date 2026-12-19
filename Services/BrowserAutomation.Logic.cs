using System.IO;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private WorkflowVariables? _vars;
    private WorkflowStepExecutor? _executor;
    private static readonly string[] LogicKinds = ["condition", "setVariable", "changeDetect", "dataFetch", "downloadFile", "apiRequest"];

    private void PrepareStudioLogic(Workflow workflow)
    {
        _vars = null; _executor = null;
        if (!workflow.Steps.Any(s => s.Enabled && WorkflowStepExecutor.Handles(s)) && !WorkflowLogic.UsesFlow(workflow)) return;
        _vars = new WorkflowVariables(_options.Variables);
        _vars.SetDynamic("page.url", () => WorkflowValue.Of(_browser.LiveCore()?.Source ?? ""));
        _executor = new WorkflowStepExecutor(workflow, _vars, new WebViewSurface(this), WorkflowStepExecutor.NewExecutionId(), line => Log?.Invoke(line));
    }

    /// <summary>The Studio's implementation of the shared step surface (WebView2 and the DevTools protocol).</summary>
    private sealed class WebViewSurface(BrowserAutomation owner) : IStepSurface
    {
        public Task<(string Url, string Body)?> ObservedJsonAsync(string urlContains, int timeoutMs, CancellationToken ct) =>
            Observation.NetworkExpectations.LatestJsonAsync(owner.Observations, urlContains, timeoutMs, ct);
        private CoreWebView2 Core => owner._browser.LiveCore();
        public string Engine => "Studio (WebView2)";
        public Uri? ApiProxy => Uri.TryCreate(owner.Proxy.ProxyUri, UriKind.Absolute, out var uri) && uri.IsLoopback ? uri : null;
        public Task<string> UrlAsync(CancellationToken ct) => Task.FromResult(Core.Source);

        public async Task<ElementProbe> ProbeAsync(string selector, BrowserStepContext context, CancellationToken ct)
        {
            var target = await owner.ReadResolvedAsync(selector);
            return target == null ? new(0, false, false, null) : new(target.Count, target.Count == 1 && target.Visible, target.Count == 1 && target.Enabled, target.Checked);
        }

        public async Task<string?> ReadTargetAsync(WorkflowStep step, string read, int timeoutMs, CancellationToken ct)
        {
            try { await owner.ResolveTargetAsync(step.Selector, timeoutMs, ct, readOnly: true); }   // self-healing wait, scrolling and ambiguity checks
            catch (TimeoutException) { return null; }
            catch (InvalidOperationException) when (step.Change?.Detect is "appeared" or "disappeared") { return null; }
            using var result = JsonDocument.Parse(await owner.ExecuteScriptAsync($"window.__autoweaver?.readTarget({Js(owner.ResolveVariables(step.Selector))},{Js(read)}) ?? null"));
            if (result.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (result.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
            var count = result.RootElement.GetProperty("count").GetInt32();
            if (count == 0) return null;
            if (count > 1) throw new InvalidOperationException($"The target matches {count} elements; it must name exactly one.");
            return result.RootElement.TryGetProperty("value", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : "";
        }

        public Task<string> ReadPageAsync(string argumentJson, CancellationToken ct) => owner.ExecuteScriptAsync($"({StepScripts.Read})({argumentJson})");
        public async Task RunStepAsync(WorkflowStep step, CancellationToken ct)
        {
            if (step.Kind != "upload") { await owner.ExecuteStepAsync(step, ct); return; }
            // The Studio sets the file through DevTools (DOM.setFileInputFiles): no file dialog opens.
            await owner.ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
            if (await owner.SetFileInputAsync(step.Selector, step.Context.Frames, step.Value) is { } error) throw new InvalidOperationException(error);
        }
        /// <summary>The Studio scopes every page script to the step's frame already (see FrameScoped).</summary>
        public IReadOnlyList<string> Frames { get; set; } = [];

        public async Task<byte[]> MhtmlAsync(CancellationToken ct)
        {
            using var result = JsonDocument.Parse(await Core.GuardedDevToolsAsync("Page.captureSnapshot", """{"format":"mhtml"}"""));
            return Encoding.UTF8.GetBytes(result.RootElement.GetProperty("data").GetString() ?? throw new InvalidOperationException("The browser returned no MHTML archive."));
        }

        public async Task<byte[]> PdfAsync(CancellationToken ct)
        {
            var file = Path.Combine(Path.GetTempPath(), "aw-print-" + Guid.NewGuid().ToString("N") + ".pdf");
            try
            {
                var settings = Core.Environment.CreatePrintSettings();
                settings.ShouldPrintBackgrounds = true;
                if (!await Core.PrintToPdfAsync(file, settings)) throw new InvalidOperationException("The Studio could not create the PDF.");
                return await File.ReadAllBytesAsync(file, ct);
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }

        public async Task<byte[]> ScreenshotAsync(CancellationToken ct)
        {
            // The whole page, not only the visible part.
            using var metrics = JsonDocument.Parse(await Core.GuardedDevToolsAsync("Page.getLayoutMetrics", "{}"));
            var size = metrics.RootElement.GetProperty("cssContentSize");
            var width = Math.Min(size.GetProperty("width").GetDouble(), 8000); var height = Math.Min(size.GetProperty("height").GetDouble(), 16000);
            using var shot = JsonDocument.Parse(await Core.GuardedDevToolsAsync("Page.captureScreenshot",
                JsonSerializer.Serialize(new { format = "png", captureBeyondViewport = true, clip = new { x = 0, y = 0, width, height, scale = 1 } })));
            return Convert.FromBase64String(shot.RootElement.GetProperty("data").GetString()!);
        }

        public async Task<byte[]?> CaptureVisualAsync(WorkflowStep step, ChangeDetectionOptions options, IReadOnlyList<string> exclude, CancellationToken ct)
        {
            // Excluded regions painted over and animations frozen in the step's document (the frame, when it has one).
            await owner.ExecuteScriptAsync($"({VisualChange.PrepareScript})({JsonSerializer.Serialize(exclude)})");
            try
            {
                if (options.Target == "page" && step.Context.Frames.Count == 0) return await ScreenshotAsync(ct);
                await Task.Delay(100, ct);
                var rectScript = options.Target == "page"
                    ? "({ count: 1, x: 0, y: 0, width: innerWidth, height: innerHeight })"
                    : $"window.__autoweaver?.rectOf({Js(owner.ResolveVariables(step.Selector))}) ?? null";
                using var rect = JsonDocument.Parse(await owner.ExecuteScriptAsync(rectScript));
                if (rect.RootElement.ValueKind != JsonValueKind.Object || rect.RootElement.GetProperty("count").GetInt32() != 1) return null;
                await Task.Delay(150, ct);   // the scroll into view settles
                using var again = JsonDocument.Parse(await owner.ExecuteScriptAsync(rectScript));
                var r = again.RootElement;
                using var scroll = JsonDocument.Parse(await Core.GuardedScriptAsync("[scrollX, scrollY]"));
                double X(string k) => r.GetProperty(k).GetDouble();
                var clip = new { x = X("x") + scroll.RootElement[0].GetDouble(), y = X("y") + scroll.RootElement[1].GetDouble(), width = Math.Max(1, X("width")), height = Math.Max(1, X("height")), scale = 1 };
                using var shot = JsonDocument.Parse(await Core.GuardedDevToolsAsync("Page.captureScreenshot", JsonSerializer.Serialize(new { format = "png", captureBeyondViewport = true, clip })));
                return Convert.FromBase64String(shot.RootElement.GetProperty("data").GetString()!);
            }
            finally { try { await owner.ExecuteScriptAsync(VisualChange.CleanupScript); } catch (Exception) { /* the page may have moved on */ } }
        }

        public async Task<DownloadCapture> ClickAndCaptureDownloadAsync(WorkflowStep step, string temporaryFolder, int startTimeoutMs, int completeTimeoutMs, CancellationToken ct)
        {
            var target = await owner.ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
            Directory.CreateDirectory(temporaryFolder);
            var temp = Path.Combine(temporaryFolder, Guid.NewGuid().ToString("N") + ".download");
            var started = new TaskCompletionSource<(CoreWebView2DownloadOperation Operation, string Suggested)>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Armed before the click: the file goes straight to AutoWeaver's folder; no Save As dialog or download bar.
            EventHandler<CoreWebView2DownloadStartingEventArgs> onStart = (_, e) =>
            {
                if (ct.IsCancellationRequested || started.Task.IsCompleted) { e.Cancel = true; return; }
                var suggested = Path.GetFileName(e.ResultFilePath);
                e.ResultFilePath = temp; e.Handled = true;
                started.TrySetResult((e.DownloadOperation, suggested));
            };
            var source = Core;
            source.DownloadStarting += onStart;
            owner._popupDownloadSink = e => onStart(null, e);   // a download that opens a new window
            try
            {
                await owner.ClickAsync(target, step, ct);
                (CoreWebView2DownloadOperation operation, string suggested) download;
                try { download = await started.Task.WaitAsync(TimeSpan.FromMilliseconds(startTimeoutMs), ct); }
                catch (TimeoutException) { throw new InvalidOperationException($"Clicking '{step.Label}' did not start a download within {startTimeoutMs / 1000.0:0.#} s."); }
                var finished = new TaskCompletionSource<CoreWebView2DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Changed(object? sender, object e)
                {
                    if (download.operation.State != CoreWebView2DownloadState.InProgress) finished.TrySetResult(download.operation.State);
                }
                CoreWebView2DownloadState state;
                download.operation.StateChanged += Changed;
                try
                {
                    Changed(null, EventArgs.Empty);
                    state = await finished.Task.WaitAsync(TimeSpan.FromMilliseconds(completeTimeoutMs), ct);
                }
                catch (TimeoutException) { throw new InvalidOperationException($"The download did not finish within {completeTimeoutMs / 1000.0:0.#} s."); }
                finally { try { download.operation.StateChanged -= Changed; } catch (Exception) { /* browser closed */ } }
                if (state != CoreWebView2DownloadState.Completed) throw new InvalidOperationException("The download was interrupted: " + download.operation.InterruptReason);
                return new(temp, download.suggested, download.operation.Uri);
            }
            finally
            {
                owner._popupDownloadSink = null;
                try { source.DownloadStarting -= onStart; } catch (Exception) { /* browser closed */ }
                if (started.Task.IsCompletedSuccessfully)
                {
                    try
                    {
                        var operation = started.Task.Result.Operation;
                        if (operation.State == CoreWebView2DownloadState.InProgress) operation.Cancel();
                    }
                    catch (Exception) { /* browser closed */ }
                }
                owner.ClosePopups();
            }
        }

        public async Task<bool> ClickSelectorAsync(string selector, int timeoutMs, CancellationToken ct)
        {
            // The first visible, enabled match (pagination is often shown twice), brought into view, then browser-level input.
            var raw = await Core.GuardedScriptAsync($$"""
                (() => { const all = [...document.querySelectorAll({{Js(selector)}})];
                  const e = all.find(x => { const s = getComputedStyle(x), r = x.getBoundingClientRect(); return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && !x.disabled && x.getAttribute('aria-disabled') !== 'true'; });
                  if (!e) return null; e.scrollIntoView({ block: 'center', inline: 'center' }); const r = e.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()
                """);
            using var point = JsonDocument.Parse(raw);
            if (point.RootElement.ValueKind != JsonValueKind.Object) return false;
            var x = point.RootElement.GetProperty("x").GetDouble(); var y = point.RootElement.GetProperty("y").GetDouble();
            await owner.CdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "none", buttons = 0 }, ct);
            await owner.CdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 1 }, ct);
            await owner.CdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1 }, ct);
            await Task.Delay(300, ct);
            try { await owner.WaitForDocumentAsync(ct, 15000); } catch (TimeoutException) { }
            return true;
        }

        private static string Js(string value) => JsonSerializer.Serialize(value);
    }
}
