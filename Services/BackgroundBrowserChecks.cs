using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Opt-in, local-only integration checks. Uses new profiles; never opens saved user workflows.</summary>
public static class BackgroundBrowserChecks
{
    public static async Task<string> RunAsync(string outputDirectory, CancellationToken ct = default, bool aiOnly = false)
    {
        var root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        await using var site = new FixtureSite();
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var results = new List<object>();
        var failures = new List<string>();
        var ordinal = 0;
        BackgroundBrowserOptions Settings(string name, bool trace = false) => new()
        {
            ProfileDirectory = Path.Combine(root, "profiles", name),
            ArtifactsDirectory = Path.Combine(root, "runs", name), ProxyServer = gateway.ProxyUri,
            Headless = true, CaptureTrace = trace
        };
        Workflow Flow(params WorkflowStep[] steps) => new()
        { Name = "Local background integration fixture", ExecutionMode = "background", StartUrl = site.Url, Steps = new(steps) };
        static WorkflowStep Step(string kind, string selector = "", string value = "", string page = "main", string[]? frames = null) => new()
        {
            Kind = kind, Label = kind, Selector = selector, Value = value, DelayMs = 0, TimeoutMs = 3000,
            Context = new() { Page = page, Frames = frames?.ToList() ?? new() }
        };
        static StepOutcome Outcome(string kind, string expected = "", string selector = "", int timeout = 1500) => new()
        { Kind = kind, Expected = expected, Selector = selector, TimeoutMs = timeout };
        static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        async Task Check(string name, Func<string, Task> check)
        {
            ct.ThrowIfCancellationRequested();
            var key = (++ordinal).ToString("00");
            if (Environment.GetCommandLineArgs().Contains("--autofill-only") && !name.StartsWith("Auto-submit")) return;
            if (aiOnly && ordinal <= 22) return;   // the non-AI checks come first
            // Optional, for focused debugging: run only checks whose name contains AW_CHECK_FILTER (or one of its "a|b" parts).
            if (Environment.GetEnvironmentVariable("AW_CHECK_FILTER") is { Length: > 0 } only
                && !only.Split('|', StringSplitOptions.RemoveEmptyEntries).Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase))) return;
            var timer = Stopwatch.StartNew();
            try { await check(key); results.Add(new { name, passed = true, elapsedMs = timer.ElapsedMilliseconds }); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { failures.Add(name + ": " + ex.Message); results.Add(new { name, passed = false, elapsedMs = timer.ElapsedMilliseconds, error = ex.Message }); }
        }
        async Task Run(Workflow workflow, string key, bool trace = false, PlaywrightWorkflowRunner? runner = null, ReplayOptions? options = null, CancellationToken? token = null)
            => await (runner ?? new()).RunAsync(workflow, options ?? new() { UseWindowsCursor = false }, Settings(key, trace), token ?? ct);
        async Task MustFail(Workflow workflow, string key, string expected, bool trace = false)
        {
            try { await Run(workflow, key, trace); }
            catch (Exception ex) when (ex.Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) { return; }
            throw new InvalidOperationException("Expected a controlled failure containing: " + expected);
        }

        await Check("Adapt Viewport persists recorded size across background repetitions", async key =>
        {
            var flow = Flow(Step("assertText", "#viewport-size", "1150x834"));
            flow.StartUrl = site.Url + "viewport-check";
            flow.AdaptedViewport = new(1150, 834);
            flow = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(flow))!;
            await Run(flow, key, options: new() { RepeatCount = 2, UseWindowsCursor = false });
        });

        await Check("Wrapped caption click uses painted text fragments in small viewport", async key =>
        {
            var flow = Flow(Enumerable.Range(0, 8).SelectMany(_ => new[] { Step("click", "#wrapped-caption") }).Append(Step("assertText", "#wrapped-count", "8")).ToArray());
            flow.StartUrl = site.Url + "wrapped-caption";
            await Run(flow, key, options: new() { UseWindowsCursor = false, Speed = 5 });
        });

        foreach (var profile in new[] { "default", "saved-headless-chrome", "saved-edge" })
        await Check("Standard user-agent headers for " + profile, async key =>
        {
            var settings = Settings(key);
            var standard = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36";
            settings.UserAgent = profile == "default" ? "" : profile == "saved-edge" ? standard + " Edg/158.0.0.0" : standard.Replace("Chrome/", "HeadlessChrome/");
            var baseline = site.IdentityHeaders.Count;
            var flow = Flow(Step("assertText", "#ua-ready", "ready")); flow.StartUrl = site.Url + "ua-check";
            await new PlaywrightWorkflowRunner().RunAsync(flow, new(), settings, ct);
            var received = site.IdentityHeaders.ToArray().Skip(baseline).ToArray();
            foreach (var route in new[] { "/ua-check", "/ua-child", "/ua-fetch" })
            {
                var request = received.FirstOrDefault(r => r.Path == route);
                Assert(request.Headers != null && request.Headers.Any(h => h.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)), "No user-agent captured for " + route);
                Assert(request.Headers!.All(h => !h.Contains("headless", StringComparison.OrdinalIgnoreCase)), "Headless token was sent for " + route);
                Assert(request.Headers.Any(h => h.Contains("Chrome/")), "Standard Chrome token missing.");
                if (profile != "default") Assert(request.Headers.Any(h => h.EndsWith(profile == "saved-edge" ? standard + " Edg/158.0.0.0" : standard)), "Saved profile was changed beyond normalisation.");
            }
            File.WriteAllText(Path.Combine(root, key + "-headers.json"), JsonSerializer.Serialize(received.Select(r => new { r.Path, r.Headers })));
        });

        foreach (var framed in new[] { false, true })
        await Check("Typing stops on " + (framed ? "frame" : "page") + " navigation without leaking into a reused selector", async key =>
        {
            var before = site.Count("/typing-leak");
            var type = Step("type", "#typing", "abcdefghijklmnopqrstuvwxyz", frames: framed ? ["#typing-frame"] : null);
            var flow = Flow(type); flow.StartUrl = site.Url + (framed ? "typing-frame" : "typing-start");
            try { await Run(flow, key, options: new() { UseWindowsCursor = false, Speed = .5 }); throw new Exception("Typing continued after navigation."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("navigated during typing")) { }
            Assert(site.Count("/typing-leak") == before, "Text reached the successor document's same-selector field.");
        });

        await Check("Semantic fallback, delayed target, type, selection and state verification", async key =>
        {
            var fill = Step("fill", "#old-name", "Ada"); fill.Candidates.Add("#name"); fill.Outcome = Outcome("value", "Ada");
            var type = Step("type", "#name", "+"); type.Outcome = Outcome("value", "Ada+");
            var select = Step("select", "#destination", "The Moon"); select.Outcome = Outcome("value", "moon");
            var check = Step("check", "#check"); check.Outcome = Outcome("checked");
            var delayed = Step("click", "#delayed"); delayed.Outcome = Outcome("text", "delayed", "#result");
            var flow = Flow(fill, type, select, check, delayed);
            await Run(flow, key, trace: true);
            Assert(flow.Steps.All(s => s.Status == "Passed"), "One of the expected steps did not pass.");
            Assert(File.Exists(Path.Combine(Settings(key).ArtifactsDirectory, "trace.zip")), "Normal trace was not persisted.");
        });

        await Check("Nested frames and open shadow-root selectors preserve context", async key =>
        {
            var nested = Step("fill", "#inside", "frame-value", frames: ["#outer", "#nested"]);
            nested.Outcome = Outcome("value", "frame-value");
            var shadow = Step("click", "#shadow >>> role=button[name=\"Shadow action\"]");
            shadow.Outcome = Outcome("text", "shadow", "#result");
            await Run(Flow(nested, shadow), key);
        });

        await Check("Duplicate target fails without clicking a candidate", async key =>
        {
            var before = site.Count("/duplicate");
            await MustFail(Flow(Step("click", ".duplicate")), key, "ambiguous");
            Assert(site.Count("/duplicate") == before, "An ambiguous element was clicked.");
        });

        var benchmark = new List<object>();
        foreach (var natural in new[] { false, true })
        {
            var mode = natural ? "natural wheel" : "fast";
            await Check($"Deleted scroll step ({mode}): a target that loads only after scrolling is found by scrolling", async key =>
            {
                var before = site.Count("/lazy-clicked");
                var flow = Flow(Step("click", "#lazy-button")); flow.StartUrl = site.Url + "lazy"; flow.NaturalScrolling = natural;
                var runner = new PlaywrightWorkflowRunner(); var lines = new List<string>(); runner.Log += lines.Add;
                var timer = Stopwatch.StartNew();
                try { await Run(flow, key, runner: runner); }
                catch (Exception ex) { throw new InvalidOperationException(ex.Message + " Log: " + string.Join(" | ", lines.TakeLast(6))); }
                benchmark.Add(new { engine = "background (Patchright)", scenario = "load-on-scroll, ~2,600 px, whole run incl. browser start", mode, ms = timer.ElapsedMilliseconds });
                Assert(site.Count("/lazy-clicked") == before + 1, "The load-on-scroll button was not clicked exactly once.");
            });
            await Check($"Target in a nested scroll area below the fold ({mode})", async key =>
            {
                var before = site.Count("/deep-clicked");
                var flow = Flow(Step("click", "#deep-button"), Step("assertText", "#deep-result", natural ? "wheel" : "")); flow.StartUrl = site.Url + "nested-scroll"; flow.NaturalScrolling = natural;
                var timer = Stopwatch.StartNew();
                await Run(flow, key);
                benchmark.Add(new { engine = "background (Patchright)", scenario = "nested scroll area below the fold, whole run incl. browser start", mode, ms = timer.ElapsedMilliseconds });
                Assert(site.Count("/deep-clicked") == before + 1, "The nested button was not clicked exactly once.");
            });
        }
        await Check("A hidden duplicate is ignored; only the visible element is clicked", async key =>
        {
            var (before, wrong) = (site.Count("/menu-clicked"), site.Count("/menu-wrong"));
            var flow = Flow(Step("click", ".menu-link")); flow.StartUrl = site.Url + "hidden-duplicate";
            await Run(flow, key);
            Assert(site.Count("/menu-clicked") == before + 1 && site.Count("/menu-wrong") == wrong, "The wrong (hidden) duplicate was used.");
        });
        await Check("WebRTC exposes no local or public IP address (no unproxied UDP)", async key =>
        {
            var settings = Settings(key);
            IReadOnlyDictionary<string, string>? values = null;
            settings.CompletedVariables = result => values = result;
            var wait = Step("waitText", "#rtc-done", "done"); wait.TimeoutMs = 10000;
            var flow = Flow(wait, Step("extract", "#rtc-result", "rtc")); flow.StartUrl = site.Url + "webrtc";
            await new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false }, settings, ct);
            var candidates = JsonSerializer.Deserialize<string[]>(values!["rtc"]) ?? [];
            // Field 5 of an ICE candidate is its address: anything other than an obfuscated "<uuid>.local" name exposes the computer.
            var leaks = candidates.Where(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries) is var parts && (parts.Length < 5 || !parts[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase))).ToArray();
            await File.WriteAllTextAsync(Path.Combine(root, "webrtc-candidates.json"), JsonSerializer.Serialize(candidates), ct);
            Assert(leaks.Length == 0, "WebRTC gathered address candidates: " + leaks.Length);
        });

        await Check("Failed outcome never repeats an accepted submission", async key =>
        {
            var before = site.Count("/submit");
            var submit = Step("click", "#submit"); submit.Outcome = Outcome("visible", selector: "#never", timeout: 350);
            await MustFail(Flow(submit), key, "Required outcome was not observed");   // the specific reason, not "Timed out" (0.20.1)
            Assert(site.Count("/submit") == before + 1, "Submission was absent or executed more than once.");
            Assert(submit.Status == "Failed", "An unverified outcome was marked successful.");
        });

        await Check("Popup arm/wait, page aliases, native file input and download", async key =>
        {
            var file = Path.Combine(root, "upload-" + key + ".txt"); await File.WriteAllTextAsync(file, "fixture-upload", ct);
            var download = Path.Combine(root, "download-" + key + ".txt");
            var popFill = Step("fill", "#popup-input", "popup-value", "child"); popFill.Outcome = Outcome("value", "popup-value");
            var upload = Step("upload", "#upload", file); upload.Outcome = Outcome("text", Path.GetFileName(file), "#upload-result");
            await Run(Flow(Step("expectPopup", value: "child"), Step("click", "#popup"), Step("waitPopup", value: "child"),
                popFill, Step("closeTab", value: "child"), upload, Step("download", value: download), Step("click", "#download"), Step("waitDownload", value: download)), key);
            Assert(await File.ReadAllTextAsync(download, ct) == "fixture-download", "Download content differs.");
        });

        await Check("Two armed popup aliases cannot consume a single popup", async key =>
            await MustFail(Flow(Step("expectPopup", value: "one"), Step("expectPopup", value: "two")), key, "Only one popup"));

        await Check("Two armed download destinations cannot consume one event", async key =>
            await MustFail(Flow(Step("download", value: Path.Combine(root, "one.txt")), Step("download", value: Path.Combine(root, "two.txt"))), key, "Only one download"));

        await Check("Explicit prompt handling completes and verifies the response", async key =>
        {
            var click = Step("click", "#prompt"); click.Outcome = Outcome("text", "accepted", "#result");
            await Run(Flow(Step("dialog", "accepted", "accept"), click), key);
        });

        await Check("Unexpected dialog stops with a controlled failure", async key =>
            await MustFail(Flow(Step("click", "#prompt")), key, "Unexpected browser dialog"));

        await Check("Fresh API values use the gateway and remain absent from artifacts", async key =>
        {
            var before = site.Count("/value");
            var one = Step("fill", "#name"); one.ApiEndpoint = site.Url + "value";
            var two = Step("fill", "#name"); two.ApiEndpoint = site.Url + "value";
            one.Outcome = Outcome("value", "{{input}}"); two.Outcome = Outcome("value", "{{input}}");
            await Run(Flow(one, two), key, trace: true);
            Assert(site.Count("/value") == before + 2, "API inputs were cached or fetched more than once.");
            Assert(one.Value == "" && two.Value == "", "API response was copied into workflow data.");
            var artifacts = Settings(key).ArtifactsDirectory;
            Assert(!File.Exists(Path.Combine(artifacts, "trace.zip")), "Private trace was persisted.");
            foreach (var path in Directory.EnumerateFiles(artifacts))
                Assert(!(await File.ReadAllTextAsync(path, ct)).Contains("fixture-api-secret", StringComparison.Ordinal), "API response leaked into artifacts.");
        });

        await Check("API fill retries the same value after the form clears its first input", async key =>
        {
            var before = site.Count("/value");
            var fill = Step("fill", "#retry-input"); fill.ApiEndpoint = site.Url + "value"; fill.TimeoutMs = 700;
            fill.Outcome = Outcome("value", "fixture-api-secret-" + (before + 1));
            await Run(Flow(fill), key);
            Assert(site.Count("/value") == before + 1, "Retry fetched another rotating API value.");
        });
        await Check("Rejected API fill stops before the next step without refetching", async key =>
        {
            var before = site.Count("/value");
            var rejected = Step("fill", "#reject-input"); rejected.ApiEndpoint = site.Url + "value"; rejected.TimeoutMs = 350;
            var next = Step("fill", "#name"); next.ApiEndpoint = site.Url + "value";
            var failed = false;
            try { await Run(Flow(rejected, next), key); }
            catch (WorkflowRunException ex) { failed = ex.Message.Contains("API fill verification failed", StringComparison.Ordinal); }
            Assert(failed && site.Count("/value") == before + 1, "Rejected fill refetched data or allowed the next step.");
        });
        await Check("API-backed action errors do not reveal fetched text", async key =>
        {
            var step = Step("key", "#name"); step.ApiEndpoint = site.Url + "value";
            var messages = new List<string>(); var runner = new PlaywrightWorkflowRunner(); runner.Log += messages.Add;
            try { await Run(Flow(step), key, runner: runner); throw new Exception("Invalid key unexpectedly succeeded."); }
            catch (InvalidOperationException ex)
            {
                Assert(!ex.ToString().Contains("fixture-api-secret", StringComparison.Ordinal), "API value leaked into the error.");
                Assert(!string.Join("\n", messages).Contains("fixture-api-secret", StringComparison.Ordinal), "API value leaked into logs.");
            }
        });

        await Check("A blocked gateway cannot fall back to direct browser traffic", async key =>
        {
            var before = site.Count("/"); gateway.Block();
            try
            {
                try { await Run(Flow(Step("wait", value: "")), key); throw new Exception("Blocked route unexpectedly loaded."); }
                catch (Microsoft.Playwright.PlaywrightException) { }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Navigation returned HTTP", StringComparison.Ordinal)) { }
                Assert(site.Count("/") == before, "Browser bypassed the blocked gateway.");
            }
            finally { gateway.UseDirect(); }
        });

        await Check("Cancellation closes the browser and releases the profile lock", async key =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var runner = new PlaywrightWorkflowRunner(); runner.Progress += _ => cancel.CancelAfter(200);
            var wait = Step("wait"); wait.DelayMs = 60000;
            var timer = Stopwatch.StartNew();
            try { await Run(Flow(wait), key, runner: runner, token: cancel.Token); throw new Exception("Cancelled run completed."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Assert(timer.Elapsed < TimeSpan.FromSeconds(15), "Cancellation did not terminate promptly.");
            using var released = new FileStream(Path.Combine(Settings(key).ProfileDirectory, "autoweaver.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert(wait.Status == "Stopped", "Cancellation status was not retained.");
        });

        await Check("A runner can be reused without retaining pages or evidence", async key =>
        {
            var runner = new PlaywrightWorkflowRunner();
            await Run(Flow(Step("expectPopup", value: "child"), Step("click", "#popup"), Step("waitPopup", value: "child")), key + "a", runner: runner);
            await Run(Flow(Step("fill", "#name", "fresh")), key + "b", runner: runner);
            using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Settings(key + "b").ArtifactsDirectory, "steps.json"), ct));
            Assert(evidence.RootElement.GetArrayLength() == 1, "Evidence from the previous run was retained.");
        });

        await Check("Initial recorded navigation visits the start page only once", async key =>
        {
            var before = site.Count("/");
            var navigate = Step("navigate"); navigate.Url = site.Url;
            await Run(Flow(navigate, Step("fill", "#name", "single-visit")), key);
            Assert(site.Count("/") == before + 1, "Initial page was navigated more than once.");
        });

        await Check("Recorded delays precede input and explicit waits respect replay speed", async key =>
        {
            var before = site.Count("/submit");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var runner = new PlaywrightWorkflowRunner(); runner.Progress += _ => cancel.CancelAfter(150);
            var submit = Step("click", "#submit"); submit.DelayMs = 2000;
            try
            {
                await Run(Flow(submit), key, runner: runner, options: new() { Speed = 2, UseWindowsCursor = false }, token: cancel.Token);
                throw new InvalidOperationException("The action completed before its recorded delay elapsed.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Assert(site.Count("/submit") == before, "Submit ran before its delay instead of waiting first.");

            var wait = Step("wait"); wait.DelayMs = 4000;
            await Run(Flow(wait), key + "scaled", options: new() { Speed = 4, UseWindowsCursor = false });
            using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Settings(key + "scaled").ArtifactsDirectory, "steps.json"), ct));
            var step = evidence.RootElement[0];
            var elapsed = step.GetProperty("finished").GetDateTimeOffset() - step.GetProperty("started").GetDateTimeOffset();
            Assert(elapsed >= TimeSpan.FromMilliseconds(900) && elapsed < TimeSpan.FromSeconds(3), "A 4-second wait at 4x did not last approximately one second.");
        });

        HostedModelClient Model(string key, Func<JsonElement, ModelProposal> respond, int limit = 30)
        {
            var modelSettings = new HostedModelSettings { Enabled = true, Model = "local-fixture-model", MaximumCallsPerRun = limit };
            new HostedModelStore(Path.Combine(root, "model-" + key + ".json")).Save(modelSettings, "fixture-key-not-a-real-credential");
            return new HostedModelClient(modelSettings, new Uri(gateway.ProxyUri), new ModelHandler(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                using var user = JsonDocument.Parse(doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                using var inventory = JsonDocument.Parse(user.RootElement.GetProperty("observations").GetString()!);
                var proposal = respond(inventory.RootElement);
                var content = JsonSerializer.Serialize(new { action = proposal.Action, selector = proposal.Selector, value = proposal.Value });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } }), Encoding.UTF8, "application/json") };
            }));
        }
        static string Control(JsonElement inventory, string label) => inventory.EnumerateArray().First(c => c.GetProperty("Label").GetString() == label).GetProperty("Selector").GetString()!;
        await Check("Hosted AI recovery selects only a live inventory target and verifies its input", async key =>
        {
            using var model = Model(key, inventory => new("target", Control(inventory, "Name"), ""));
            var fill = Step("fill", "#stale-selector", "AI recovered"); fill.TimeoutMs = 200; fill.Outcome = Outcome("value", "{{input}}");
            var flow = Flow(fill); flow.UseAiRecovery = true; var settings = Settings(key); settings.ModelClient = model;
            await new PlaywrightWorkflowRunner().RunAsync(flow, new(), settings, ct);
            Assert(fill.Status == "Passed", "Recovered fill did not pass verification.");
        });
        await Check("Autonomous task completes bounded actions and checks an independent outcome", async key =>
        {
            var calls = 0;
            using var model = Model(key, inventory => ++calls == 1 ? new("fill", Control(inventory, "Name"), "Autonomous Ada") : new("done", "", ""));
            var agent = Step("agent", value: "Fill the name with Autonomous Ada"); agent.TimeoutMs = 10000; agent.Outcome = Outcome("value", "Autonomous Ada", "#name");
            var settings = Settings(key); settings.ModelClient = model;
            await new PlaywrightWorkflowRunner().RunAsync(Flow(agent), new(), settings, ct);
            Assert(agent.Status == "Passed" && calls == 2, "Autonomous step did not finish with verified evidence.");
        });
        await Check("A model claiming done cannot bypass the required outcome", async key =>
        {
            using var model = Model(key, _ => new("done", "", ""));
            var agent = Step("agent", value: "Fill the name"); agent.Outcome = Outcome("value", "not-filled", "#name", 200);
            var settings = Settings(key); settings.ModelClient = model;
            try { await new PlaywrightWorkflowRunner().RunAsync(Flow(agent), new(), settings, ct); throw new Exception("False success."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Required outcome was not observed")) { }   // the specific reason (0.20.1)
        });
        await Check("AI cannot invent targets or repeat a completed submission", async key =>
        {
            using var rogue = Model(key + "r", _ => new("click", "#submit", ""));
            var agent = Step("agent", value: "Submit the form"); agent.Outcome = Outcome("text", "submitted", "#result");
            var settings = Settings(key + "r"); settings.ModelClient = rogue; var before = site.Count("/submit");
            try { await new PlaywrightWorkflowRunner().RunAsync(Flow(agent), new(), settings, ct); throw new Exception("Invented target was accepted."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("outside the current visible inventory")) { }
            Assert(site.Count("/submit") == before, "Rogue target caused input.");
            using var repeat = Model(key, inventory => new("click", Control(inventory, "Submit"), ""));
            settings = Settings(key); settings.ModelClient = repeat;
            try { await new PlaywrightWorkflowRunner().RunAsync(Flow(agent), new(), settings, ct); throw new Exception("Repeated action accepted."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("repeat a completed action")) { }
            Assert(site.Count("/submit") == before + 1, "Submission was repeated.");
        });
        await Check("AI observation excludes entered values and enforces the run call limit", async key =>
        {
            var observed = ""; using var model = Model(key, inventory => { observed += inventory.GetRawText(); return new("wait", "", ""); }, 1);
            var fill = Step("fill", "#name", "private-value-never-in-inventory");
            var agent = Step("agent", value: "Wait until ready"); agent.Outcome = Outcome("text", "done", "#result");
            var settings = Settings(key); settings.ModelClient = model;
            try { await new PlaywrightWorkflowRunner().RunAsync(Flow(fill, agent), new(), settings, ct); throw new Exception("Call limit ignored."); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("model-call limit")) { }
            Assert(!observed.Contains("private-value-never-in-inventory"), "Input value leaked into model observation.");
        });

        await Check("Every repetition and subsequent job starts without previous browser storage", async key =>
        {
            var flow = Flow(Step("click", "#fresh-run"), Step("assertText", "#result", "fresh"));
            var iterations = new HashSet<int>();
            var runner = new PlaywrightWorkflowRunner();
            runner.Progress += progress => iterations.Add(progress.Iteration);
            await Run(flow, key, runner: runner, options: new() { RepeatCount = 3 });
            Assert(iterations.SetEquals(new[] { 1, 2, 3 }), "Repeat progress lost its iteration number.");
            await Run(flow, key);
        });
        await Check("Headless native identity, pointer movement and wheel events", async key =>
        {
            var settings = Settings(key);
            IReadOnlyDictionary<string, string>? values = null;
            settings.CompletedVariables = result => values = result;
            var flow = Flow(Step("click", "#identity"), Step("scroll"), Step("click", "#identity"), Step("extract", "#identity-result", "identity"));
            flow.Steps[1].Y = 600; flow.NaturalScrolling = true;   // wheel events are what this check is about
            await new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false }, settings, ct);
            using var data = JsonDocument.Parse(values!["identity"]);
            var identity = data.RootElement;
            Assert(identity.GetProperty("brands").GetArrayLength() > 0, "Native client hint brands were cleared.");
            Assert(identity.GetProperty("platform").GetString() == "Windows", "Native platform was changed.");
            Assert(identity.GetProperty("moves").GetInt32() > 10, "Pointer path did not emit browser events.");
            Assert(identity.GetProperty("wheels").GetInt32() > 0, "Scroll did not emit wheel events.");
            await File.WriteAllTextAsync(Path.Combine(root, "native-browser-diagnostics.json"), identity.GetRawText(), ct);
        });
        await Check("Auto-submit fill verifies the fresh destination instead of waiting for the removed input", async key =>
        {
            var before = site.Count("/auto-destination");
            var fill = Step("fill", "#auto-pin", "1234");
            var checkpoint = Step("navigate", value: "checkpoint"); checkpoint.Url = site.Url + "auto-destination?token=recorded";
            var flow = Flow(fill, checkpoint, Step("fill", "#destination-name", "Ada")); flow.StartUrl = site.Url + "auto-submit";
            await Run(flow, key);
            Assert(site.Count("/auto-destination") == before + 1, "Auto-submitted form was repeated or the stale URL was visited.");
        });
        // 0.20.4: Stop latency, measured many times (one slow Stop in six runs took 10.1 s). Each run starts a browser,
        // clicks a far button (the page glides towards it) and is stopped as the page starts to move. Every Stop must end
        // the run promptly with nothing clicked and no browser or driver process left; the distribution, the browser
        // start time and the slowest run's phases are written to stop-latency.json.
        await Check("Stop during a glide, repeated: every run ends promptly, nothing is clicked, no browser process is left", async key =>
        {
            var repeats = int.TryParse(Environment.GetEnvironmentVariable("AW_STOP_REPEATS"), out var r) && r > 0 ? r : 12;
            const long boundMs = 2000;
            var runs = new List<(long Ms, long CancelCallMs, long LaunchedMs, long ReadyMs, string[] Phases)>();
            using var self = Process.GetCurrentProcess();
            int? handlesBefore = null;
            var clock = Stopwatch.StartNew();
            var trace = new ConcurrentQueue<(long At, string What)>();
            BrowserCrashGuard.TraceSink = what => trace.Enqueue((clock.ElapsedMilliseconds, what));
            try
            {
                for (var i = 1; i <= repeats; i++)
                {
                    trace.Clear();
                    var (scrolled, clicked) = (site.Count("/glide-scrolling"), site.Count("/far-clicked"));
                    var flow = Flow(Step("click", "#far")); flow.StartUrl = site.Url + "glide"; flow.Steps[0].TimeoutMs = 15000;
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var started = clock.ElapsedMilliseconds;
                    var run = Run(flow, key + "-" + i, token: cancel.Token);
                    var wait = Stopwatch.StartNew();
                    while (site.Count("/glide-scrolling") == scrolled && !run.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(5, ct);
                    Assert(!run.IsCompleted, $"Run {i} ended before the page started to glide.");
                    var stoppedAt = clock.ElapsedMilliseconds;
                    cancel.Cancel();
                    var cancelCall = clock.ElapsedMilliseconds - stoppedAt;
                    try { await run; throw new InvalidOperationException($"Run {i} completed although it was stopped."); }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                    var ms = clock.ElapsedMilliseconds - stoppedAt;
                    var phases = trace.ToArray();
                    long At(string what) => phases.FirstOrDefault(p => p.What == what) is { What: not null } hit ? hit.At - started : -1;
                    runs.Add((ms, cancelCall, At("bg: launched"), At("bg: page ready"), phases.Where(p => p.At >= stoppedAt).Select(p => $"+{p.At - stoppedAt} ms {p.What}").ToArray()));
                    Assert(site.Count("/far-clicked") == clicked, $"Run {i}: the far button was clicked after Stop.");
                    // The cause of the 10 s Stop: the driver was stopped while its browser was still closing. The browser
                    // must have closed before the driver is told to stop.
                    var closedAt = Array.FindIndex(phases, p => p.What == "bg: browser closed");
                    var driverAt = Array.FindIndex(phases, p => p.What == "playwright: stopping driver");
                    Assert(closedAt >= 0 && driverAt > closedAt, $"Run {i}: the driver was stopped before the browser had closed: " + string.Join(" | ", runs[^1].Phases));
                    var leftovers = 0;
                    for (var w = 0; w < 30; w++)
                    {
                        leftovers = NetworkProbe.Descendants().Count(BrowserOrDriver);
                        if (leftovers == 0) break;
                        await Task.Delay(100, ct);
                    }
                    Assert(leftovers == 0, $"Run {i} left {leftovers} browser or driver processes behind.");
                    if (i == 1) { GC.Collect(); GC.WaitForPendingFinalizers(); self.Refresh(); handlesBefore = self.HandleCount; }
                }
            }
            finally { BrowserCrashGuard.TraceSink = null; }
            GC.Collect(); GC.WaitForPendingFinalizers(); self.Refresh();
            var sorted = runs.Select(x => x.Ms).Order().ToArray();
            var slowest = runs.MaxBy(x => x.Ms);
            await File.WriteAllTextAsync(Path.Combine(root, "stop-latency.json"), JsonSerializer.Serialize(new
            {
                repeats, boundMs, stopMs = runs.Select(x => x.Ms), medianMs = sorted[sorted.Length / 2], maxMs = sorted[^1],
                cancelCallMs = runs.Select(x => x.CancelCallMs), browserLaunchedMs = runs.Select(x => x.LaunchedMs), pageReadyMs = runs.Select(x => x.ReadyMs),
                handlesAfterFirstRun = handlesBefore, handlesAfterLastRun = self.HandleCount, slowestPhases = slowest.Phases
            }, new JsonSerializerOptions { WriteIndented = true }), ct);
            Assert(sorted[^1] < boundMs, $"The slowest Stop took {sorted[^1]} ms (bound {boundMs} ms; median {sorted[sorted.Length / 2]} ms): " + string.Join(" | ", slowest.Phases));
        });

        // 0.20.4: Pause and Resume at step boundaries, with the Studio's semantics: the step in progress finishes, the
        // run waits before the next step (the page is kept), Resume continues there, and Stop ends a paused run at once.
        await Check("Pause at a step boundary: the current step finishes, the run waits, Resume continues; Stop ends a paused run at once", async key =>
        {
            Assert(!new PlaywrightWorkflowRunner().RequestPause(), "An idle runner accepted a pause.");
            var (a, b) = (site.Count("/pause-a"), site.Count("/pause-b"));
            var flow = Flow(Step("click", "#pause-a"), Step("click", "#pause-b")); flow.StartUrl = site.Url + "pause";
            var runner = new PlaywrightWorkflowRunner(); var changes = new List<bool>(); var lines = new List<string>();
            runner.PauseChanged += paused => { lock (changes) changes.Add(paused); };
            runner.Log += line => { lock (lines) lines.Add(line); };
            var asked = false;
            runner.Progress += progress => { if (progress.Index == 0 && !asked) asked = runner.RequestPause(); };
            var run = Run(flow, key, runner: runner);
            var wait = Stopwatch.StartNew();
            while (!runner.IsPaused && !run.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20, ct);
            Assert(asked && runner.IsPaused, "The run did not pause at the step boundary: " + string.Join(" | ", lines.TakeLast(4)));
            Assert(site.Count("/pause-a") == a + 1, "The step in progress did not finish before the pause.");
            Assert(ReferenceEquals(runner.PausedBefore, flow.Steps[1]), "The run did not pause before the next step.");
            await Task.Delay(800, ct);
            Assert(site.Count("/pause-b") == b && !run.IsCompleted, "The next step ran while the run was paused.");
            runner.Resume();
            await run.WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert(site.Count("/pause-b") == b + 1 && flow.Steps.All(s => s.Status == "Passed"), "After Resume the run did not continue with the next step.");
            lock (changes) Assert(changes.SequenceEqual([true, false]), "PauseChanged was not raised once for the pause and once for the resume: " + string.Join(",", changes));

            // Stop while paused: the run ends at once and the next step never runs.
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stopper = new PlaywrightWorkflowRunner(); var stopAsked = false;
            stopper.Progress += progress => { if (progress.Index == 0 && !stopAsked) stopAsked = stopper.RequestPause(); };
            var second = Flow(Step("click", "#pause-a"), Step("click", "#pause-b")); second.StartUrl = site.Url + "pause";
            var stopped = Run(second, key + "-stop", runner: stopper, token: cancel.Token);
            wait.Restart();
            while (!stopper.IsPaused && !stopped.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20, ct);
            Assert(stopper.IsPaused, "The second run did not pause.");
            var timer = Stopwatch.StartNew(); cancel.Cancel();
            try { await stopped; throw new InvalidOperationException("A paused run completed after Stop."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Assert(timer.ElapsedMilliseconds < 2000, $"Stop while paused took {timer.ElapsedMilliseconds} ms.");
            Assert(site.Count("/pause-b") == b + 1 && !stopper.IsPaused, "The paused step ran after Stop, or the runner stayed paused.");
            using var released = new FileStream(Path.Combine(Settings(key + "-stop").ProfileDirectory, "autoweaver.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });

        // 0.20.4: the browser's proxy (the gateway) is unreachable: the page load fails closed (never direct) and the
        // run says it was the connection, with the browser's error code, not a target problem.
        await Check("An unreachable gateway fails closed with the connection error, not a target problem", async key =>
        {
            var before = site.Count("/");
            var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); var port = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
            var settings = Settings(key); settings.ProxyServer = "http://127.0.0.1:" + port;
            var trace = new ConcurrentQueue<string>();
            BrowserCrashGuard.TraceSink = trace.Enqueue;
            try { await new PlaywrightWorkflowRunner().RunAsync(Flow(Step("click", "#submit")), new() { UseWindowsCursor = false }, settings, ct); throw new Exception("The run passed without its gateway."); }
            catch (WorkflowRunException ex)
            {
                Assert(ex.Message.Contains("could not be loaded", StringComparison.Ordinal) && ex.Message.Contains("net::ERR_", StringComparison.Ordinal),
                    "The failure did not name the connection error: " + ex.Message + " Trace: " + string.Join(" | ", trace.Where(t => t.Contains("fail", StringComparison.Ordinal))));
                Assert(!ex.Message.Contains("127.0.0.1", StringComparison.Ordinal), "The failure message carried an address.");
            }
            finally { BrowserCrashGuard.TraceSink = null; }
            Assert(site.Count("/") == before, "The browser reached the website without its gateway.");
        });

        await Check("Click guard rechecks layout after hover without a second press", async key =>
        {
            var flow = Flow(Step("click", "#resize"), Step("assertText", "#count", "1"),
                Step("assertText", "#outside", "0"));
            flow.StartUrl = site.Url + "changing-layout";
            await Run(flow, key, options: new() { UseWindowsCursor = false, Speed = 5 });
        });
        await Check("Click guard reports a covered control without exposing page content", async key =>
        {
            var flow = Flow(Step("click", "#blocked"));
            flow.StartUrl = site.Url + "changing-layout";
            try { await Run(flow, key); }
            catch (Exception ex)
            {
                Assert(ex.Message.Contains("intercepted", StringComparison.OrdinalIgnoreCase)
                    && !ex.Message.Contains("PRIVATE_MARKER"), "Expected a redacted interception reason. " + ex.Message);
                return;
            }
            throw new Exception("The covered control should not be clicked.");
        });

        // Opt-in endurance: AW_ENDURANCE=N runs N successful workflows and N/4 failing ones back to back, recording the
        // host's memory, handles and threads and any browser processes left behind after each run.
        if (int.TryParse(Environment.GetEnvironmentVariable("AW_ENDURANCE"), out var rounds) && rounds > 0)
            await Check($"Endurance: {rounds} successful and {rounds / 4} failing background runs", async key =>
            {
                var samples = new List<object>();
                using var self = Process.GetCurrentProcess();
                var cpuStart = self.TotalProcessorTime; var wall = Stopwatch.StartNew();
                for (var i = 1; i <= rounds + rounds / 4; i++)
                {
                    var failing = i > rounds;
                    var flow = Flow(Step("click", failing ? "#does-not-exist" : "#fresh-run"));
                    flow.Steps[0].TimeoutMs = 800;
                    var timer = Stopwatch.StartNew();
                    // A successful negative case or a startup failure must fail the endurance check.
                    if (failing) await MustFail(flow, key + "-" + i, "Stage: target lookup.");
                    else await Run(flow, key + "-" + i);
                    var leftovers = 0;
                    for (var w = 0; w < 30; w++) { leftovers = NetworkProbe.Descendants().Count(BrowserOrDriver); if (leftovers == 0) break; await Task.Delay(100); }
                    self.Refresh();
                    samples.Add(new { run = i, failing, ms = timer.ElapsedMilliseconds, workingSetMb = self.WorkingSet64 / 1048576.0, managedMb = GC.GetTotalMemory(true) / 1048576.0, handles = self.HandleCount, threads = self.Threads.Count, leftoverBrowserProcesses = leftovers });
                    Assert(leftovers == 0, $"Run {i} left {leftovers} browser processes behind.");
                }
                self.Refresh();
                var cpu = (self.TotalProcessorTime - cpuStart).TotalSeconds / wall.Elapsed.TotalSeconds / Environment.ProcessorCount * 100;
                await File.WriteAllTextAsync(Path.Combine(root, "endurance-background.json"), JsonSerializer.Serialize(new { rounds, hostCpuPercentOfMachine = cpu, wallSeconds = wall.Elapsed.TotalSeconds, samples }, new JsonSerializerOptions { WriteIndented = true }), ct);
            });
        await File.WriteAllTextAsync(Path.Combine(root, "scroll-benchmark.json"), JsonSerializer.Serialize(benchmark, new JsonSerializerOptions { WriteIndented = true }), ct);
        var report = Path.Combine(root, "background-browser-checks.json");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { passed = results.Count - failures.Count, failed = failures.Count, checks = results }, new JsonSerializerOptions { WriteIndented = true }), ct);
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures) + Environment.NewLine + "Report: " + report);
        return report;
    }

    /// <summary>A browser (Edge, Chrome for Testing, its headless shell) or Playwright driver process (endurance used to miss chrome.exe).</summary>
    private static bool BrowserOrDriver(NetworkProbe.Proc p) => p.Name.StartsWith("msedge", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("chrome", StringComparison.OrdinalIgnoreCase)
        || p.Name.StartsWith("headless_shell", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("node.exe", StringComparison.OrdinalIgnoreCase);

    private sealed class ModelHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request); }

    private sealed class FixtureSite : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();
        public readonly ConcurrentQueue<(string Path, string[] Headers)> IdentityHeaders = new();
        private readonly ConcurrentBag<Task> _clients = new();
        private readonly Task _accept;
        public string Url { get; }
        public FixtureSite()
        {
            _listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
            _accept = AcceptAsync();
        }
        public int Count(string path) => _counts.GetValueOrDefault(path);
        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                { var client = await _listener.AcceptTcpClientAsync(_stop.Token); _clients.Add(ServeAsync(client)); }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }
        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(10000);
                    var stream = client.GetStream(); using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    var first = await reader.ReadLineAsync(timeout.Token); if (first == null) return;
                    var identityHeaders = new List<string>();
                    string? line; do
                    {
                        line = await reader.ReadLineAsync(timeout.Token);
                        if (line != null && (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Sec-CH-UA", StringComparison.OrdinalIgnoreCase))) identityHeaders.Add(line);
                    } while (!string.IsNullOrEmpty(line));
                    var path = first.Split(' ')[1].Split('?')[0]; _counts.AddOrUpdate(path, 1, (_, previous) => previous + 1);
                    IdentityHeaders.Enqueue((path, identityHeaders.ToArray()));
                    var type = "text/html; charset=utf-8";
                    var body = path switch
                    {
                        "/" => Html,
                        "/frame" => "<iframe id='nested' src='/nested'></iframe>",
                        "/nested" => "<label>Nested input<input id='inside'></label>",
                        "/popup" => "<input id='popup-input'>",
                        "/auto-submit" => "<form action='/auto-destination'><input type='hidden' name='token' value='fresh'><input id='auto-pin' oninput=\"if(this.value.length===4)this.form.submit()\"></form>",
                        "/auto-destination" => "<div style='height:1000px'></div><input id='destination-name'>",
                        "/lazy" => LazyPage,
                        "/nested-scroll" => NestedScrollPage,
                        "/hidden-duplicate" => HiddenDuplicatePage,
                        "/webrtc" => WebRtcPage,
                        "/glide" => GlidePage,
                        "/changing-layout" => """
                            <style>button {width:420px;height:60px} #cover {position:absolute;inset:0;background:white}</style>
                            <button id="resize" onpointerenter="this.style.width='70px'">Resize</button>
                            <div style="position:relative"><button id="blocked">Blocked</button><div id="cover">PRIVATE_MARKER</div></div>
                            <output id="count">0</output><output id="outside">0</output>
                            <script>document.addEventListener('mousedown', e => {
                              document.getElementById(e.target.id==='resize'?'count':'outside').textContent++;
                            });</script>
                            """,
                        "/viewport-check" => "<div id='viewport-size'></div><script>document.querySelector('#viewport-size').textContent=innerWidth+'x'+innerHeight</script>",
                        "/wrapped-caption" => "<style>body{margin:0}.wrap{width:460px;margin:50px;font:24px Arial;line-height:1.6}</style><div class='wrap'><span id='wrapped-caption' onclick=\"document.querySelector('#wrapped-count').textContent=++window.count\">A food donation point where customers can donate long life food to local charities</span></div><div id='wrapped-count'>0</div><script>window.count=0</script>",
                        "/ua-check" => "<iframe src='/ua-child'></iframe><div id='ua-ready'>waiting</div><script>fetch('/ua-fetch').then(()=>{document.querySelector('#ua-ready').textContent='ready'})</script>",
                        "/ua-child" => "<p>Frame loaded</p>",
                        "/typing-start" => "<input id='typing' oninput=\"location.href='/typing-end'\">",
                        "/typing-end" => "<input id='typing' autofocus oninput=\"fetch('/typing-leak')\">",
                        "/typing-frame" => "<iframe id='typing-frame' src='/typing-start'></iframe>",
                        "/pause" => "<button id='pause-a' onclick=\"fetch('/pause-a')\">First</button><button id='pause-b' onclick=\"fetch('/pause-b')\">Second</button>",
                        "/value" => "fixture-api-secret-" + Count(path),
                        "/download" => "fixture-download",
                        _ => "ok"
                    };
                    if (path is "/value" or "/download") type = "text/plain; charset=utf-8";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var headers = "HTTP/1.1 200 OK\r\nContent-Type: " + type + "\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n";
                    if (path == "/download") headers += "Content-Disposition: attachment; filename=fixture.txt\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n"), timeout.Token);
                    await stream.WriteAsync(bytes, timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _listener.Stop(); await _accept;
            await Task.WhenAll(_clients); _stop.Dispose();
        }
        // The button exists only after the page has been scrolled near its end (content loaded on scroll).
        private const string LazyPage = """
<!doctype html><html><body><h1>Lazy list</h1><div style="height:2600px">Scroll for more</div><div id="sentinel">loading…</div>
<script>
new IntersectionObserver(entries => { if (entries.some(e => e.isIntersecting) && !document.querySelector('#lazy-button')) {
  const b = document.createElement('button'); b.id = 'lazy-button'; b.textContent = 'Load-on-scroll action';
  b.onclick = () => fetch('/lazy-clicked'); document.body.append(b, Object.assign(document.createElement('div'), { style: 'height:400px' })); } }).observe(document.querySelector('#sentinel'));
</script></body></html>
""";
        // A far button on a long page: clicking it glides the page; the first scroll event is reported to the server.
        private const string GlidePage = """
<!doctype html><html><body><div style="height:9000px">Long page</div><button id="far" onclick="fetch('/far-clicked')">Far</button><div style="height:400px"></div>
<script>addEventListener('scroll', () => { if (!window.__glide) { window.__glide = 1; fetch('/glide-scrolling'); } }, { passive: true });</script></body></html>
""";
        // A button at the end of a nested scroll area that itself starts below the fold.
        private const string NestedScrollPage = """
<!doctype html><html><body><div style="height:1500px">Page content</div>
<div id="box" style="height:240px;width:420px;overflow:auto;border:1px solid #888"><div style="height:1600px">Long list</div>
<button id="deep-button" onclick="document.querySelector('#deep-result').textContent = (window.wheels > 0 ? 'wheel' : 'jump'); fetch('/deep-clicked')">Deep action</button></div>
<div id="deep-result"></div><div style="height:800px"></div>
<script>window.wheels = 0; addEventListener('wheel', () => window.wheels++, { capture: true, passive: true });</script></body></html>
""";
        // The same link twice: a collapsed (hidden) mobile menu and the visible desktop menu.
        private const string HiddenDuplicatePage = """
<!doctype html><html><body>
<nav id="mobile" style="display:none"><a class="menu-link" href="#" onclick="fetch('/menu-wrong');return false">Account</a></nav>
<nav id="desktop"><a class="menu-link" href="#" onclick="fetch('/menu-clicked');return false">Account</a></nav>
</body></html>
""";
        // Gathers WebRTC candidates against a STUN server; the launch policy must allow no unproxied UDP addresses.
        private const string WebRtcPage = """
<!doctype html><html><body><pre id="rtc-result"></pre><div id="rtc-done"></div><script>
(async () => {
  const found = [];
  try {
    const pc = new RTCPeerConnection({ iceServers: [{ urls: 'stun:stun.l.google.com:19302' }] });
    pc.createDataChannel('probe');
    pc.onicecandidate = e => { if (e.candidate && e.candidate.candidate) found.push(e.candidate.candidate); };
    await pc.setLocalDescription(await pc.createOffer());
    await new Promise(r => setTimeout(r, 3000));
    pc.close();
  } catch (err) { found.push('error ' + err.name); }
  document.querySelector('#rtc-result').textContent = JSON.stringify(found);
  document.querySelector('#rtc-done').textContent = 'done';
})();
</script></body></html>
""";
        private const string Html = """
<!doctype html><html><head><title>AutoWeaver local background checks</title></head><body>
<input id="reject-input" oninput="this.value='';"><input id="retry-input" oninput="if(!this.dataset.retried){this.dataset.retried=1;this.value='';}"><label>Name<input id="name"></label><select id="destination"><option value="mars">Mars</option><option value="moon">The Moon</option></select>
<input type="checkbox" id="check"><div id="result"></div>
<button id="identity" style="position:fixed;right:10px;bottom:10px;z-index:1000">Read browser</button><pre id="identity-result"></pre>
<button id="fresh-run" onclick="document.querySelector('#result').textContent=(localStorage.getItem('prior')||sessionStorage.getItem('prior')||document.cookie.includes('prior='))?'stale':'fresh';localStorage.setItem('prior','yes');sessionStorage.setItem('prior','yes');document.cookie='prior=yes; Path=/'">Check fresh storage</button>
<button id="submit" onclick="fetch('/submit',{method:'POST'}).then(()=>document.querySelector('#result').textContent='submitted')">Submit</button>
<button class="duplicate" onclick="fetch('/duplicate')">Edit</button><button class="duplicate" onclick="fetch('/duplicate')">Edit</button>
<button id="popup" onclick="window.open('/popup','_blank')">Open popup</button>
<button id="prompt" onclick="document.querySelector('#result').textContent=prompt('Fixture prompt')||'dismissed'">Prompt</button>
<a id="download" href="/download" download>Download fixture</a>
<input id="upload" type="file" onchange="document.querySelector('#upload-result').textContent=this.files[0]?.name||''"><div id="upload-result"></div>
<iframe id="outer" src="/frame"></iframe><div id="shadow"></div>
<script>
const root=document.querySelector('#shadow').attachShadow({mode:'open'});
root.innerHTML='<button>Shadow action</button>';
root.querySelector('button').onclick=()=>document.querySelector('#result').textContent='shadow';
setTimeout(()=>{const b=document.createElement('button');b.id='delayed';b.textContent='Delayed';b.onclick=()=>document.querySelector('#result').textContent='delayed';document.body.append(b);},250);
let moves=0,wheels=0;
document.addEventListener('mousemove',()=>moves++);document.addEventListener('wheel',()=>wheels++);
document.querySelector('#identity').onclick=()=>{
  document.body.style.minHeight='2000px';
  document.querySelector('#identity-result').textContent=JSON.stringify({userAgent:navigator.userAgent,brands:navigator.userAgentData.brands,platform:navigator.userAgentData.platform,
    screen:[screen.width,screen.height],available:[screen.availWidth,screen.availHeight],window:[outerWidth,outerHeight],viewport:[innerWidth,innerHeight],dpr:devicePixelRatio,moves,wheels});
};
</script></body></html>
""";
    }
}
