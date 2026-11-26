using System.IO;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;
using Microsoft.Playwright;

namespace AutoWeaver.Services;

public sealed partial class PlaywrightWorkflowRunner
{
    private WorkflowVariables? _vars;
    private WorkflowStepExecutor? _executor;

    /// <summary>Sets up typed variables and the shared step executor for a run that uses schema-3 steps or conditions.</summary>
    private void PrepareLogic(Workflow workflow, IBrowserContext context, Func<IPage> page, string proxy, double speed)
    {
        _vars = null; _executor = null;
        if (!workflow.Steps.Any(s => s.Enabled && WorkflowStepExecutor.Handles(s)) && !WorkflowLogic.UsesFlow(workflow)) return;
        _vars = new WorkflowVariables(_variables);
        _vars.SetDynamic("page.url", () => WorkflowValue.Of(page().Url));
        _executor = new WorkflowStepExecutor(workflow, _vars, new PatchrightSurface(this, context, page, proxy, speed), WorkflowStepExecutor.NewExecutionId(), line => Log?.Invoke(line)) { AiProviderForTests = _aiStepProviderForTests, Unattended = _unattendedRun };
    }

    /// <summary>The Background engine's implementation of the shared step surface.</summary>
    private sealed class PatchrightSurface(PlaywrightWorkflowRunner runner, IBrowserContext context, Func<IPage> page, string proxy, double speed) : IStepSurface
    {
        public Task<(string Url, string Body)?> ObservedJsonAsync(string urlContains, int timeoutMs, CancellationToken ct) =>
            Observation.NetworkExpectations.LatestJsonAsync(runner.Observations, urlContains, timeoutMs, ct);
        public string Engine => "Background (Patchright)";
        public Uri? ApiProxy => Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.IsLoopback ? uri : null;
        public Task<string> UrlAsync(CancellationToken ct) => Task.FromResult(page().Url);

        public async Task<ElementProbe> ProbeAsync(string selector, BrowserStepContext stepContext, CancellationToken ct)
        {
            var locator = runner.Locator(page(), stepContext, selector);
            var count = await locator.CountAsync().WaitAsync(ct);
            if (count != 1) return new(count, false, false, null);
            bool? isChecked = null;
            try { isChecked = await locator.IsCheckedAsync(new() { Timeout = 1000 }); } catch (PlaywrightException) { }
            return new(1, await locator.IsVisibleAsync(), await locator.IsEnabledAsync(new() { Timeout = 1000 }), isChecked);
        }

        public async Task<string?> ReadTargetAsync(WorkflowStep step, string read, int timeoutMs, CancellationToken ct)
        {
            var probe = new WorkflowStep { Id = step.Id, Kind = "extract", Label = step.Label, Selector = step.Selector, Candidates = step.Candidates, Context = step.Context, TimeoutMs = timeoutMs, DelayMs = 0 };
            ILocator target;
            try { target = await runner.FindAsync(page(), probe, ct, speed); }
            catch (System.TimeoutException) { return null; }
            return await target.EvaluateAsync<string?>("(e, read) => { if (read === 'html') return e.outerHTML; if (read.startsWith('attr:')) return e.getAttribute(read.slice(5)); "
                + "if (read === 'value') return ('value' in e) ? String(e.value) : e.textContent; return (e.innerText ?? e.textContent ?? '').replace(/\\u00a0/g, ' ').trim(); }", read);
        }

        public IReadOnlyList<string> Frames { get; set; } = [];

        public async Task RunStepAsync(WorkflowStep step, CancellationToken ct)
        {
            using var api = new ApiValueProvider(new Uri(proxy));
            await runner.ExecuteAsync(step, api, ct, speed);
        }

        /// <summary>The step's frame (any origin: Patchright enters cross-origin frames too), or the main frame.</summary>
        private Task<IFrame> FrameAsync(CancellationToken ct) => runner.FrameOfAsync(page(), new BrowserStepContext { Frames = Frames.ToList() }, ct, 10000);

        public async Task<string> ReadPageAsync(string argumentJson, CancellationToken ct)
        {
            var result = await (await FrameAsync(ct)).EvaluateAsync<JsonElement?>($"({StepScripts.Read})({argumentJson})").WaitAsync(ct);
            return result?.GetRawText() ?? "null";
        }

        public async Task<byte[]> MhtmlAsync(CancellationToken ct)
        {
            var session = await context.NewCDPSessionAsync(page());
            try
            {
                var result = await session.SendAsync("Page.captureSnapshot", new Dictionary<string, object> { ["format"] = "mhtml" }).WaitAsync(ct);
                return Encoding.UTF8.GetBytes(result?.GetProperty("data").GetString() ?? throw new InvalidOperationException("The browser returned no MHTML archive."));
            }
            finally { try { await session.DetachAsync(); } catch (PlaywrightException) { } }
        }

        public async Task<byte[]> PdfAsync(CancellationToken ct)
        {
            try { return await page().PdfAsync(new() { PrintBackground = true, Format = "A4" }).WaitAsync(ct); }
            catch (PlaywrightException) { throw new NotSupportedException("PDF capture needs a headless background run (scheduled runs are headless). Use MHTML or a screenshot for headed runs."); }
        }

        public async Task<byte[]?> CaptureVisualAsync(WorkflowStep step, ChangeDetectionOptions options, IReadOnlyList<string> exclude, CancellationToken ct)
        {
            var current = page();
            var scope = new BrowserStepContext { Frames = step.Context.Frames.ToList() };
            var masks = exclude.Select(selector => runner.Locator(current, scope, runner.Resolve(selector))).ToList();
            if (options.Target == "page" && step.Context.Frames.Count == 0)
                return await current.ScreenshotAsync(new() { FullPage = true, Type = ScreenshotType.Png, Mask = masks, MaskColor = VisualChange.MaskColor, Animations = ScreenshotAnimations.Disabled, Caret = ScreenshotCaret.Hide, Timeout = 30000 }).WaitAsync(ct);
            ILocator target;
            if (options.Target == "page")   // the page inside the step's frame: the frame's box
                target = runner.Locator(current, new BrowserStepContext { Frames = step.Context.Frames.SkipLast(1).ToList() }, step.Context.Frames[^1]);
            else
            {
                var probe = new WorkflowStep { Id = step.Id, Kind = "extract", Label = step.Label, Selector = step.Selector, Candidates = step.Candidates, Context = step.Context, TimeoutMs = step.TimeoutMs, DelayMs = 0 };
                try { target = await runner.FindAsync(current, probe, ct, speed); }
                catch (System.TimeoutException) { return null; }
            }
            return await target.ScreenshotAsync(new() { Type = ScreenshotType.Png, Mask = masks, MaskColor = VisualChange.MaskColor, Animations = ScreenshotAnimations.Disabled, Caret = ScreenshotCaret.Hide, Timeout = 30000 }).WaitAsync(ct);
        }

        public Task<byte[]> ScreenshotAsync(CancellationToken ct) => page().ScreenshotAsync(new() { FullPage = true, Type = ScreenshotType.Png, Timeout = 30000 }).WaitAsync(ct);

        public async Task<DownloadCapture> ClickAndCaptureDownloadAsync(WorkflowStep step, string temporaryFolder, int startTimeoutMs, int completeTimeoutMs, CancellationToken ct)
        {
            var current = page();
            var target = await runner.FindAsync(current, step, ct, speed);   // self-healing; ambiguous targets are refused there
            // Armed before the click, on every page of the run, so downloads opened from a new tab or popup are caught too.
            var signal = new TaskCompletionSource<IDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IDownload> onDownload = (_, d) => signal.TrySetResult(d);
            EventHandler<IPage> onPage = (_, p) => p.Download += onDownload;
            foreach (var p in context.Pages) p.Download += onDownload;
            context.Page += onPage;
            try
            {
                await runner.MovePointerToTargetAsync(current, target, step, speed, ct);
                await target.ClickAsync(new() { Delay = runner._rhythm.PressHold(), Position = runner.AimOf(target) });
                IDownload download;
                try { download = await signal.Task.WaitAsync(TimeSpan.FromMilliseconds(startTimeoutMs), ct); }
                catch (System.TimeoutException) { throw new InvalidOperationException($"Clicking '{step.Label}' did not start a download within {startTimeoutMs / 1000.0:0.#} s."); }
                Directory.CreateDirectory(temporaryFolder);
                var temp = Path.Combine(temporaryFolder, Guid.NewGuid().ToString("N") + ".download");
                try { await download.SaveAsAsync(temp).WaitAsync(TimeSpan.FromMilliseconds(completeTimeoutMs), ct); }
                catch (System.TimeoutException) { await download.CancelAsync(); throw new InvalidOperationException($"The download did not finish within {completeTimeoutMs / 1000.0:0.#} s."); }
                if (await download.FailureAsync() is { } failure) throw new InvalidOperationException("The download failed: " + failure);
                return new(temp, download.SuggestedFilename, download.Url);
            }
            finally
            {
                context.Page -= onPage;
                foreach (var p in context.Pages) p.Download -= onDownload;
            }
        }

        public async Task<bool> ClickSelectorAsync(string selector, int timeoutMs, CancellationToken ct)
        {
            var current = page();
            var all = runner.Locator(current, new BrowserStepContext { Frames = Frames.ToList() }, selector);
            var count = await all.CountAsync().WaitAsync(ct);
            // Pagination is often shown twice (above and below the list): the first visible, enabled match is used.
            for (var i = 0; i < count; i++)
            {
                var candidate = all.Nth(i);
                if (!await candidate.IsVisibleAsync() || !await candidate.IsEnabledAsync() || await candidate.GetAttributeAsync("aria-disabled") == "true") continue;
                var probe = new WorkflowStep { Kind = "click", Label = "Content Discovery", TimeoutMs = timeoutMs };
                await runner.MovePointerToTargetAsync(current, candidate, probe, speed, ct);
                await candidate.ClickAsync(new() { Delay = runner._rhythm.PressHold(), Position = runner.AimOf(candidate), Timeout = timeoutMs });
                try { await current.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 15000 }); } catch (System.TimeoutException) { }
                return true;
            }
            return false;
        }
    }
}
