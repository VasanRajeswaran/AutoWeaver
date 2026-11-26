using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Agent;

namespace AutoWeaver;

/// <summary>
/// --agent-browser-check: the SAME browser-contract cases (<see cref="IAiModeBrowser"/>) run against both engines, the
/// Studio adapter (WebView2, a hidden window) and <see cref="BackgroundAgentBrowser"/> (Patchright, through a gateway of
/// this process on a protected route: an upstream proxy relay), on a small loopback fixture website: observation parity
/// (same-origin frame, open shadow root and its text), element identity, click / fill / key / select / check,
/// navigation and Back, popups (the clicked link followed; forms, scripts and other websites refused where the engine
/// requires it), filtered downloads (saved with correct bytes; refused by type and by size, a stream of unknown size
/// cancelled while it streams; nothing written anywhere), uploads, renderer crash and recovery, every link fetched exactly
/// once (no prefetch), the protected route (refused before start; a lost route stops every action and nothing reaches
/// the website), the private-browser requirement, the kill-on-close job and every process gone after DisposeAsync. Then
/// the AI Mode panel: a Background task paused when the route goes direct, and the window closed while a task runs.
/// Only processes this check started are counted, by PID; nothing else is touched.
/// </summary>
public partial class MainWindow
{
    internal static async Task CheckAgentBrowserAsync(string file)
    {
        var lines = new List<string> { "INFO · Agent browser contract · the same cases on both engines · loopback fixture website" };
        var ok = true;
        void Result(string engine, string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · [{engine}] {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        var only = Environment.GetEnvironmentVariable("AW_CHECK_FILTER");
        bool Wanted(string name) => string.IsNullOrEmpty(only) || only.Split('|').Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase));
        await using var site = new BrowserCheckSite();
        var work = Path.Combine(Path.GetTempPath(), "aw-agent-browser-check-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var signatures = new Dictionary<string, List<string>>();
        // The protected route of these checks: an upstream proxy (a second gateway of this process, on the direct route,
        // relaying to the loopback website). For the gateways that use it, the route is "Upstream", i.e. protected.
        using var relay = new BrowserProxyGateway();
        relay.Start(); relay.UseDirect();
        var relayProxy = new UpstreamProxy("http", "127.0.0.1", relay.Port, null, null);
        static async Task<bool> UntilAsync(Func<bool> condition, double seconds) { var w = Stopwatch.StartNew(); while (!condition() && w.Elapsed.TotalSeconds < seconds) await Task.Delay(100); return condition(); }

        // ---------------------------------------------------------------- the shared cases
        async Task RunCases(string engine, IAiModeBrowser b, Func<Task> crash, Func<IEnumerable<string>> profileFolders, Func<IEnumerable<string>> tempDownloadFolders, Action<bool> requireRoute, BrowserProxyGateway route)
        {
            var version = 0;
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var ct = limit.Token;
            var counts = site.Snapshot();   // requests before this engine's cases
            var expected = new ConcurrentDictionary<string, int>();   // requests the cases asked for, per path
            void Expect(string path, int n = 1) => expected.AddOrUpdate(path, n, (_, c) => c + n);
            async Task<AiModeObservation> Observe() => await b.ObserveAsync(++version, [], "", ct);
            static AiModeElement? Find(AiModeObservation o, string label, string? role = null) =>
                o.Elements.FirstOrDefault(e => e.Label.Contains(label, StringComparison.OrdinalIgnoreCase) && (role == null || e.Role == role));
            static AiModeElement El(AiModeObservation o, string label, string? role = null) => Find(o, label, role)
                ?? throw new InvalidOperationException($"no element '{label}' on {o.Url} (title '{o.Title}', {o.Elements.Count} elements: {string.Join(", ", o.Elements.Take(14).Select(e => e.Label))})");
            async Task Act(string kind, AiModeElement e, string value = "")
            {
                var step = new WorkflowStep { Kind = kind, Label = "AI Mode", Selector = e.Key, Value = value, TimeoutMs = 8000, DelayMs = 0 };
                step.Context.Frames.AddRange(e.FrameChain);
                await b.SetActingAsync(true);
                try { await b.RunStepAsync(step, ct); await Task.Delay(350, ct); }
                finally { await b.SetActingAsync(false); }
            }
            async Task Open(string path = "") { if (path.Length == 0 || path == "/") Expect("/"); else Expect("/" + path.TrimStart('/').Split('?')[0]); await b.NavigateAsync(site.Url + path.TrimStart('/'), ct); }
            async Task<bool> Until(Func<bool> condition, double seconds) { var w = Stopwatch.StartNew(); while (!condition() && w.Elapsed.TotalSeconds < seconds) await Task.Delay(100, ct); return condition(); }
            async Task Case(string name, Func<Task<(bool, string)>> body)
            {
                if (!Wanted(name)) return;
                var clock = Stopwatch.StartNew();
                try { var (pass, detail) = await body(); Result(engine, name, pass, $"{detail}; {clock.ElapsedMilliseconds} ms"); }
                catch (Exception ex) { Result(engine, name, false, $"{ex.GetType().Name}: {ex.Message}; {clock.ElapsedMilliseconds} ms; at {string.Join(" < ", (ex.StackTrace ?? "").Split('\n').Take(4).Select(l => l.Trim()))}"); }
            }

            await Case("engine name", () => Task.FromResult((b.Engine == engine, $"Engine = {b.Engine}")));

            await Case("observation: page, same-origin frame and open shadow root (elements and text)", async () =>
            {
                await Open();
                var o = await Observe();
                signatures[engine] = o.Elements.Select(e => $"{e.Role}|{e.Label}|{e.Tag}|{e.Type}|{e.Frame}|{e.FrameChain.Count}|{(e.Key.Contains(" >>> ") ? "shadow" : "")}|{e.Required}|{e.Disabled}|{e.Editable}|{string.Join("/", e.Options)}").ToList();
                var frame = Find(o, "Frame input"); var shadow = Find(o, "Shadow action");
                var shadowText = o.Text.Contains("Shadow note: ready");
                var pageText = b is IAgentPageText reader ? await reader.PageTextAsync(ct) ?? "" : "";
                var pass = Find(o, "Name", "textbox") != null && Find(o, "Destination")?.Options.Contains("The Moon") == true && Find(o, "Subscribe")?.Checked == false
                    && frame is { FrameChain.Count: 1, Frame: "Inner frame" } && shadow != null && shadow.Key.Contains(" >>> ") && Find(o, "Attachment")?.Role == "file"
                    && o.Frames.Contains("Inner frame") && o.Headings.Contains("Agent browser fixture") && !o.Elements.Any(e => e.Type == "password")
                    && shadowText && pageText.Contains("Shadow note: ready") && pageText.Contains("Agent browser fixture") && b is IAgentObservedBrowser { Observations: not null };
                return (pass, $"{o.Elements.Count} elements; frame input chain {frame?.FrameChain.Count}; shadow key {shadow?.Key}; shadow-root text in the observation {shadowText}, in PageTextAsync {pageText.Contains("Shadow note: ready")}; {o.ObserveMs:0} ms to observe");
            });

            await Case("element identity: a key names exactly the element observed, with its label unchanged", async () =>
            {
                async Task<(bool Before, bool After)> Try(string button)
                {
                    await Open("identity");
                    var o = await Observe();
                    var before = await b.ElementMatchesAsync(El(o, "Target action"));
                    await Act("click", El(o, button));
                    return (before, await b.ElementMatchesAsync(El(o, "Target action")));
                }
                var renamed = await Try("Rename it");    // the label computed now differs from the one observed
                var copied = await Try("Copy it");       // two elements carry the key
                var replaced = await Try("Replace it");  // one element carries it, but it is a copy, not the one observed
                return (renamed.Before && !renamed.After && copied.Before && !copied.After && replaced.Before && !replaced.After,
                    $"renamed: before {renamed.Before}, after {renamed.After}; copied: before {copied.Before}, after {copied.After}; replaced by a copy: before {replaced.Before}, after {replaced.After}");
            });

            await Case("not pressed: a click that provably sent nothing is reported as not pressed; a click that pressed never is", async () =>
            {
                // The target is gone before the click: no press is sent, so the failure says so (ControlNotPressedException).
                await Open("identity");
                var o = await Observe();
                var target = El(o, "Target action");
                await Act("click", El(o, "Remove it"));
                string notPressed;
                var step = new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = target.Key, TimeoutMs = 2500, DelayMs = 0 };
                try { await b.RunStepAsync(step, ct); notPressed = "the click SUCCEEDED"; }
                catch (ControlNotPressedException ex) { notPressed = "not pressed (" + AiProviders.Trim(ex.InnerException?.Message ?? "", 80) + ")"; }
                catch (Exception ex) { notPressed = "a plain failure: " + ex.GetType().Name; }
                // The page swaps the button away as it is pressed: the press reached the page, so whatever the step's
                // outcome, it is never reported as not pressed.
                await Open("identity");
                var swap = El(await Observe(), "Swap on press");
                string pressed;
                step = new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = swap.Key, TimeoutMs = 2500, DelayMs = 0 };
                try { await b.RunStepAsync(step, ct); pressed = "done"; }
                catch (ControlNotPressedException) { pressed = "reported as NOT PRESSED (wrong)"; }
                catch (Exception ex) { pressed = "failed after the press: " + AiProviders.Trim(ex.Message, 80); }
                var swapped = (await Observe()).Elements.Any(e => e.Label == "Swapped");
                return (notPressed.StartsWith("not pressed") && !pressed.Contains("NOT PRESSED") && swapped,
                    $"removed target: {notPressed}; swapped on press: {pressed} (the page reacted {swapped})");
            });

            await Case("re-rendered element: a click goes to the one element with the same role and name, never to a guess", async () =>
            {
                // The page replaces every control (new ids, names, classes) after the observation: the click still reaches
                // the one "Save details" button, once, and the agent is told.
                await Open("dynamic");
                var o = await Observe();
                await Act("fill", El(o, "City", "textbox"), "Leeds");
                await Task.Delay(400, ct);
                o = await Observe();
                var save = El(o, "Save details");
                await Act("click", El(o, "Re-render"));   // the page replaces its controls; "save" is now stale
                var stale = !await b.ElementMatchesAsync(save);
                var posts = site.Count("/api/dynamic");
                Expect("/api/dynamic");
                await Act("click", save);
                var saved = await Until(() => site.Count("/api/dynamic") == posts + 1, 10) && site.LastDynamic == "Leeds";
                var told = (await Observe()).Messages.Any(m => m.Contains("re-rendered “Save details”"));
                // Two buttons with that name after the re-render: no guess, nothing pressed.
                await Open("dynamic?twins=1");
                o = await Observe();
                var twinSave = El(o, "Save details");
                await Act("click", El(o, "Re-render"));
                var twinsPosts = site.Count("/api/dynamic");
                string twin;
                try { await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = twinSave.Key, TimeoutMs = 2500, DelayMs = 0 }, ct); twin = "CLICKED"; }
                catch (ControlNotPressedException) { twin = "not pressed"; }
                catch (Exception ex) { twin = "failed: " + ex.GetType().Name; }
                var noGuess = twin == "not pressed" && site.Count("/api/dynamic") == twinsPosts;
                return (stale && saved && told && noGuess, $"stale key refused by identity {stale}; saved once with the right value {saved} ('{site.LastDynamic}'); agent told {told}; two candidates: {twin}, posts {site.Count("/api/dynamic") - twinsPosts}");
            });

            if (b is IAgentObservedBrowser { Observations: { } hub } && engine == "background")
                await Case("page errors are still recorded for the agent (Background: no init script, so downloads are never held back)", async () =>
                {
                    await Open("identity");
                    var o = await Observe();
                    var before = hub.ConsoleEntries().Count;
                    await Act("click", El(o, "Throw error"));
                    var entries = hub.ConsoleEntries().Skip(before).ToList();
                    var seen = entries.Any(e => e.Text.Contains("fixture boom"));
                    return (seen, $"{entries.Count} new console entries; the page error was recorded {seen} ({AiProviders.Trim(string.Join(" | ", entries.Select(e => e.Text)), 160)})");
                });

            await Case("re-rendering never redirects a click to another control: the other row's Delete, or an approved control", async () =>
            {
                // Draft A's Delete is the one observed; draft B's is hidden then. The page removes row A and shows row B:
                // B's Delete has the same role and name but another row, so it is not taken for A's. Nothing is deleted.
                await Open("drafts");
                var o = await Observe();
                var deleteA = El(o, "Delete");
                var onlyOne = o.Elements.Count(e => e.Label == "Delete") == 1;
                await Act("click", El(o, "Replace draft A"));
                var deletes = site.Count("/api/delete");
                string rowResult;
                try { await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = deleteA.Key, TimeoutMs = 2500, DelayMs = 0 }, ct); rowResult = "CLICKED"; }
                catch (ControlNotPressedException) { rowResult = "not pressed"; }
                catch (Exception ex) { rowResult = "failed: " + ex.GetType().Name; }
                var nothingDeleted = site.Count("/api/delete") == deletes;
                // An approved click: its control is re-rendered identically (same row, same name), yet it is not redirected.
                await Open("dynamic");
                o = await Observe();
                var save = El(o, "Save details");
                await Act("click", El(o, "Re-render"));
                var posts = site.Count("/api/dynamic");
                string approved;
                try { await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = AiModeStepLabels.Approved, Selector = save.Key, TimeoutMs = 2500, DelayMs = 0 }, ct); approved = "CLICKED"; }
                catch (ControlNotPressedException ex) { approved = "not pressed (" + AiProviders.Trim(ex.InnerException?.Message ?? "", 60) + ")"; }
                catch (Exception ex) { approved = "failed: " + ex.GetType().Name; }
                var nothingPosted = site.Count("/api/dynamic") == posts;
                return (onlyOne && rowResult == "not pressed" && nothingDeleted && approved.StartsWith("not pressed") && nothingPosted,
                    $"other row: {rowResult}, deleted {site.Count("/api/delete") - deletes}; approved control replaced: {approved}, posted {site.Count("/api/dynamic") - posts}");
            });

            await Case("form facts for each control: method, action (overrides win), hidden input names (never values), unlisted fields", async () =>
            {
                await Open("forms");
                var o = await Observe();
                AiModeElement F(string label) => El(o, label);
                var search = F("Search"); var query = F("Query"); var order = F("Place order"); var preview = F("Preview"); var signIn = F("Sign in"); var outside = F("Outside");
                var notes = new List<string>(); var pass = true;
                void Require(bool ok, string what) { pass &= ok; if (!ok) notes.Add("WRONG " + what); }
                Require(search.Form.Length > 0 && search.Form == query.Form && search.FormMethod == "get" && search.FormAction == site.Url + "search" && search.FormHidden.Count == 0, $"GET search form: {search.Form} {search.FormMethod} {search.FormAction}");
                Require(order.FormMethod == "post" && order.FormAction == site.Url + "order" && order.FormHidden.SequenceEqual(["csrf", "cart"]) && order.Form != search.Form, $"POST form: {order.FormMethod} {order.FormAction} [{string.Join(",", order.FormHidden)}]");
                Require(preview.Form == order.Form && preview.FormMethod == "get" && preview.FormAction == site.Url + "preview", $"overrides: {preview.FormMethod} {preview.FormAction}");
                Require(signIn.FormUnlistedFields >= 1 && signIn.FormMethod == "post", $"password form: unlisted {signIn.FormUnlistedFields}");
                Require(outside.Form == "" && outside.FormMethod == "" && outside.FormAction == "" && outside.FormHidden.Count == 0 && outside.FormUnlistedFields == 0, "outside any form");
                var noValues = !System.Text.Json.JsonSerializer.Serialize(o).Contains("secret-token-value");
                Require(noValues, "a hidden input's value appeared");
                return (pass, notes.Count > 0 ? string.Join("; ", notes) : $"search {search.FormMethod} {search.FormAction.Replace(site.Url, "/")}; order {order.FormMethod} {order.FormAction.Replace(site.Url, "/")} hidden [{string.Join(",", order.FormHidden)}]; preview {preview.FormMethod} {preview.FormAction.Replace(site.Url, "/")}; sign-in unlisted {signIn.FormUnlistedFields}; outside empty; no hidden values {noValues}");
            });

            await Case("website policy in the browser: redirects, meta refresh, scripts, windows, frames, fetch/beacon/WebSocket, downloads, workers, the agent's own navigation; third-party subresources still load", async () =>
            {
                if (b is not IAgentNavigationGuard guard) return (false, "the browser does not enforce a website policy");
                if (site.PolicyHostsError is { } fixtureError) return (false, "fixture: " + fixtureError);
                // A task's policy through the default mapping (AgentNavigationRules): 127.0.0.2 is a blocked website; the
                // allowed websites are 127.0.0.1 only (Unattended); 127.0.0.3 is a third party whose script and image an allowed
                // page uses; 127.0.0.4 is outside the allowed websites (the agent's own approved navigation there excepted).
                var taskPolicy = new AgentPolicy { Mode = "unattended", BlockedSites = ["127.0.0.2"], AllowedSites = ["127.0.0.1"], AllowDownloads = true };
                var Rule = AgentNavigationRules.For(() => taskPolicy, () => []);
                string B = site.BlockedUrl, C = site.ThirdPartyUrl, D = site.OutsideUrl;
                var notes = new List<string>(); var pass = true;
                void Require(bool ok, string what) { pass &= ok; notes.Add((ok ? "" : "WRONG ") + what); }
                int AtB(string path) => site.CountAt("127.0.0.2", path);
                bool OnPolicy() => b.CurrentUrl == site.Url + "p/policy";
                var first = guard.BlockedRequests.Count;
                var folder = Path.Combine(work, engine + "-policy-downloads");
                guard.NavigationPolicy = Rule;
                var capture = b.CaptureDownloads(folder, _ => { });
                try
                {
                    // The agent's own navigation: to the blocked website, refused before any request; to an address outside the
                    // allowed websites that the runtime approved (initiator Agent), opened.
                    string own;
                    try { await b.NavigateAsync(B + "p/agent-blocked", ct); own = "OPENED"; } catch (InvalidOperationException ex) { own = ex.Message; }
                    Require(own.Contains("was not opened") && own.Contains("blocked for this task") && AtB("/p/agent-blocked") == 0, $"agent → blocked website: refused, requests 0 ({AiProviders.Trim(own, 90)})");
                    var outBefore = site.CountAt("127.0.0.4", "/p/agent-out");   // the site is shared by both engines' cases
                    await b.NavigateAsync(D + "p/agent-out", ct);
                    Require(b.CurrentUrl.StartsWith(D) && site.CountAt("127.0.0.4", "/p/agent-out") == outBefore + 1, $"agent → approved address outside the list: opened ({b.CurrentUrl.Replace(D, "D/")}, requests {site.CountAt("127.0.0.4", "/p/agent-out") - outBefore})");

                    async Task Press(string label, int wait = 1200) { await b.NavigateAsync(site.Url + "p/policy", ct); await Act("click", El(await Observe(), label)); await Task.Delay(wait, ct); }

                    await Press("Server redirect to blocked");
                    Require(AtB("/p/landed") == 0 && await Until(OnPolicy, 5), $"302 → blocked website: requests {AtB("/p/landed")}, page stayed {OnPolicy()}");

                    var hopBefore = site.CountAt("127.0.0.4", "/p/out-redirect");
                    await Press("Server redirect out of scope", 2000);
                    var hop = guard.BlockedRequests.Skip(first).LastOrDefault(r => r.Request.Target.Host == "127.0.0.4" && r.Request.Target.AbsolutePath == "/p/out-redirect");
                    var hopSent = site.CountAt("127.0.0.4", "/p/out-redirect") - hopBefore;
                    var back = await Until(OnPolicy, 10);
                    // Both engines before sending (Background: the redirect filter decides each hop before it is requested).
                    Require(hop is { BeforeSending: true } && hopSent == 0 && back, $"302 → outside the list: stopped before sending {hop?.BeforeSending == true} ({hop?.Layer}), requests {hopSent}, page stayed {back}");

                    await Press("Meta refresh to blocked", 2000);
                    Require(AtB("/p/meta-landed") == 0 && b.CurrentUrl.Contains("/p/meta"), $"meta refresh → blocked website: requests {AtB("/p/meta-landed")}, page stayed {b.CurrentUrl.Contains("/p/meta")}");

                    await Press("Script to blocked");
                    Require(AtB("/p/js-landed") == 0 && OnPolicy(), $"location = blocked website: requests {AtB("/p/js-landed")}, page stayed {OnPolicy()}");

                    await Press("Script out of scope");
                    var told = (await Observe()).Messages.FirstOrDefault(m => m.Contains("127.0.0.4") && m.Contains("blocked")) ?? "";
                    Require(site.CountAt("127.0.0.4", "/p/out") == 0 && OnPolicy() && told.Length > 0, $"page navigation outside the list: requests {site.CountAt("127.0.0.4", "/p/out")}, page stayed {OnPolicy()}, agent told: {AiProviders.Trim(told, 140)}");

                    await Press("Form to another site");
                    Require(site.CountAt("127.0.0.4", "/p/form-target") == 0 && OnPolicy(), $"form.submit() to a website outside the list: requests {site.CountAt("127.0.0.4", "/p/form-target")}, page stayed {OnPolicy()}");

                    await Press("Window to blocked", 2000);
                    Require(AtB("/p/win") == 0 && b.OpenPages == 1 && OnPolicy(), $"new window → blocked website: requests {AtB("/p/win")}, pages {b.OpenPages}");

                    await Press("Contact blocked", 2500);
                    var status = (await Observe()).Text;
                    Require(AtB("/p/fetch") == 0 && AtB("/p/beacon") == 0 && AtB("/p/ws") == 0, $"fetch / beacon / WebSocket → blocked website: requests {AtB("/p/fetch")}/{AtB("/p/beacon")}/{AtB("/p/ws")} (page: {(status.Contains("fetch failed") ? "fetch failed" : status.Contains("fetch answered") ? "fetch answered" : "?")}, {(status.Contains("socket OPEN") ? "socket OPEN" : "socket not open")})");

                    await Press("Download from blocked", 2500);
                    var saved = SafeFiles(folder).Count();
                    Require(AtB("/p/file.csv") == 0 && saved == 0, $"download from the blocked website: requests {AtB("/p/file.csv")}, files saved {saved}");

                    await Press("Start worker", 3000);
                    var worker = (await Observe()).Text.Contains("worker registered") ? "registered" : "refused";
                    Require(AtB("/p/sw-fetch") == 0, $"service worker ({worker}) → blocked website: requests {AtB("/p/sw-fetch")}");

                    // Frames of the blocked website and of one outside the list are refused; the third party's script and image load.
                    await b.NavigateAsync(site.Url + "p/frames", ct);
                    await Task.Delay(1500, ct);
                    var frames = await Observe();
                    var thirdParty = frames.Text.Contains("third-party script ran") && site.CountAt("127.0.0.3", "/p/lib.js") >= 1 && site.CountAt("127.0.0.3", "/p/pixel.gif") >= 1;
                    Require(AtB("/p/frame-blocked") == 0 && site.CountAt("127.0.0.4", "/p/frame-out") == 0 && thirdParty,
                        $"frames: blocked website {AtB("/p/frame-blocked")}, outside the list {site.CountAt("127.0.0.4", "/p/frame-out")} requests; third-party script and image loaded {thirdParty}");

                    Require(site.TotalAt("127.0.0.2") == 0, $"requests that reached the blocked website at all: {site.TotalAt("127.0.0.2")}");
                    var stopped = guard.BlockedRequests.Skip(first).ToList();
                    notes.Add("stopped: " + string.Join(", ", stopped.GroupBy(r => $"{r.Request.Kind}/{r.Layer}{(r.BeforeSending ? "" : " (after)")}").Select(g => $"{g.Key} ×{g.Count()}")));
                    if (b is BackgroundAgentBrowser relayed) notes.Add($"proxy relay refusals {relayed.RelayRefusedForChecks}");
                    if (b is BrowserAutomation.AiModeBrowser studioRelayed) notes.Add($"proxy relay refusals {studioRelayed.OwnerForChecks.AiRelayRefusedForChecks}");
                }
                finally { guard.NavigationPolicy = null; capture.Dispose(); }
                return (pass, string.Join("; ", notes));
            });

            await Case("\"don't leave this site\" hold: a page-opened window (target=_blank and window.open) to another website is refused before any request, though the popup rule allows it; without the hold the same link is followed", async () =>
            {
                if (b is not IAgentNavigationGuard guard) return (false, "the browser does not enforce a website policy");
                if (site.PolicyHostsError is { } fixtureError) return (false, "fixture: " + fixtureError);
                // The runtime's guard callback (AutonomousAgentRuntime.Navigation.cs), answered by the matrix with the task's
                // holds (row N1): Unattended with no website list, so other websites are allowed unless LeaveSite is held.
                var unattended = new AgentPolicy { Mode = "unattended" };
                IReadOnlyCollection<AgentActionKind> holds = [];
                guard.NavigationPolicy = r =>
                {
                    var d = AgentPermissionEngine.Navigation(unattended, [], r.Target.ToString(), r.FromUrl, r.Kind == AgentRequestKind.Frame,
                        r.Kind is AgentRequestKind.TopLevel or AgentRequestKind.Frame or AgentRequestKind.Popup, r.Initiator is AgentRequestInitiator.Agent or AgentRequestInitiator.Person, "", holds);
                    return d.Verdict == AgentVerdict.Allow ? AgentNavigationVerdict.Allow : AgentNavigationVerdict.Block(d.Reason.TrimEnd('.'));
                };
                // The panel's popup rule, which does not know the holds: it allows any website here.
                Func<Uri, string?> allowAll = _ => null;
                if (b is BackgroundAgentBrowser bgRule) bgRule.PopupPolicy = allowAll;
                if (b is BrowserAutomation.AiModeBrowser stRule) stRule.PopupPolicy = allowAll;
                var notes = new List<string>(); var pass = true;
                void Require(bool ok, string what) { pass &= ok; notes.Add((ok ? "" : "WRONG ") + what); }
                int AtD(string path) => site.CountAt("127.0.0.4", path);
                bool OnHolds() => b.CurrentUrl == site.Url + "p/holds";
                try
                {
                    // Control, no hold: the clicked target=_blank link to the other website is followed (1 request).
                    var controlBefore = AtD("/p/hold-control");
                    await b.NavigateAsync(site.Url + "p/holds", ct);
                    await Act("click", El(await Observe(), "Control link"));
                    var followed = await Until(() => b.CurrentUrl.StartsWith(site.OutsideUrl), 10) && AtD("/p/hold-control") == controlBefore + 1;
                    Require(followed, $"no hold: the link to the other website is followed ({b.CurrentUrl.Replace(site.OutsideUrl, "D/").Replace(site.Url, "/")})");
                    while (b.OpenPages > 1) await b.BackAsync(ct);

                    // "Don't leave this site": LeaveSite on hold.
                    holds = AgentInstructionParser.HoldKinds(AgentHolds.LeaveSite);
                    var first = guard.BlockedRequests.Count;
                    var linkBefore = AtD("/p/hold-link"); var scriptBefore = AtD("/p/hold-script");
                    await b.NavigateAsync(site.Url + "p/holds", ct);
                    await Act("click", El(await Observe(), "Link to another site"));
                    await Task.Delay(1500, ct);
                    var link = AtD("/p/hold-link") - linkBefore;
                    Require(link == 0 && OnHolds() && b.OpenPages == 1, $"hold, target=_blank: requests {link}, page stayed {OnHolds()}, pages {b.OpenPages}");
                    await Act("click", El(await Observe(), "Script window to another site"));
                    await Task.Delay(1500, ct);
                    var script = AtD("/p/hold-script") - scriptBefore;
                    var told = (await Observe()).Messages.Any(m => m.Contains("127.0.0.4") && (m.Contains("on hold") || m.Contains("not followed")));
                    Require(script == 0 && OnHolds() && b.OpenPages == 1 && told, $"hold, window.open: requests {script}, page stayed {OnHolds()}, pages {b.OpenPages}, agent told {told}");
                    var byGuard = guard.BlockedRequests.Skip(first).Where(r => r.Request.Kind == AgentRequestKind.Popup && r.Reason.Contains("on hold")).ToList();
                    Require(byGuard.Count >= 1, $"refused by the request guard with the hold's reason: {byGuard.Count} ({AiProviders.Trim(byGuard.FirstOrDefault()?.Reason ?? "none", 90)})");
                }
                finally
                {
                    guard.NavigationPolicy = null;
                    if (b is BackgroundAgentBrowser bgReset) bgReset.PopupPolicy = null;
                    if (b is BrowserAutomation.AiModeBrowser stReset) stReset.PopupPolicy = null;
                }
                return (pass, string.Join("; ", notes));
            });

            await Case("proxy relay: one request per plain-HTTP connection (a second request on it, to a blocked website, is never forwarded); chunked bodies by their framing; its own refusal", async () =>
            {
                var policyRelay = b is BackgroundAgentBrowser bgRelay ? bgRelay.RelayForChecks : b is BrowserAutomation.AiModeBrowser stRelay ? stRelay.OwnerForChecks.AiRelayForChecks : null;
                if (policyRelay == null || b is not IAgentNavigationGuard guard) return (false, "no relay");
                if (site.PolicyHostsError is { } fixtureError) return (false, "fixture: " + fixtureError);
                var blockedPolicy = new AgentPolicy { Mode = "unattended", BlockedSites = ["127.0.0.2"] };
                guard.NavigationPolicy = AgentNavigationRules.For(() => blockedPolicy, () => []);
                try
                {
                    string Host(string url) => new Uri(url).Authority;
                    async Task<string> Raw(string request)
                    {
                        using var client = new TcpClient();
                        await client.ConnectAsync(IPAddress.Loopback, policyRelay.Port, ct);
                        var stream = client.GetStream();
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(10000);
                        var answer = new MemoryStream(); var buffer = new byte[8192];
                        try { int n; while ((n = await stream.ReadAsync(buffer, limit.Token)) > 0) answer.Write(buffer, 0, n); }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
                        return Encoding.UTF8.GetString(answer.ToArray());
                    }
                    var B = site.BlockedUrl;
                    // Two requests in one write on one keep-alive connection: the first (allowed) is answered, the second
                    // (to the blocked website) is never forwarded, and the connection is closed after the first answer.
                    Expect("/second");
                    var pair = await Raw($"GET {site.Url}second HTTP/1.1\r\nHost: {Host(site.Url)}\r\nConnection: keep-alive\r\nProxy-Connection: keep-alive\r\n\r\n"
                        + $"GET {B}p/pipelined HTTP/1.1\r\nHost: {Host(B)}\r\nConnection: keep-alive\r\n\r\n");
                    var firstAnswered = pair.Contains("Second page");
                    var secondSent = site.CountAt("127.0.0.2", "/p/pipelined");
                    // A chunked POST, then a pipelined request to the blocked website: the body arrives whole, nothing after it is sent.
                    Expect("/api/dynamic");
                    var chunked = await Raw($"POST {site.Url}api/dynamic HTTP/1.1\r\nHost: {Host(site.Url)}\r\nTransfer-Encoding: chunked\r\nConnection: keep-alive\r\n\r\n5\r\nchunk\r\n6\r\ned-ok!\r\n0\r\n\r\n"
                        + $"GET {B}p/after-chunked HTTP/1.1\r\nHost: {Host(B)}\r\n\r\n");
                    var body = site.LastDynamic;
                    var afterChunked = site.CountAt("127.0.0.2", "/p/after-chunked");
                    // The same request to the blocked website on its own connection: refused by the relay itself.
                    var alone = await Raw($"GET {B}p/alone HTTP/1.1\r\nHost: {Host(B)}\r\n\r\n");
                    var refused = alone.StartsWith("HTTP/1.1 403") && alone.Contains("Blocked by AutoWeaver") && site.CountAt("127.0.0.2", "/p/alone") == 0;
                    return (firstAnswered && secondSent == 0 && chunked.Contains("200 OK") && body == "chunked-ok!" && afterChunked == 0 && refused,
                        $"first answered {firstAnswered}, second (blocked website) forwarded {secondSent}; chunked body '{body}', request after it forwarded {afterChunked}; alone: {alone.Split("\r\n")[0]} (requests {site.CountAt("127.0.0.2", "/p/alone")})");
                }
                finally { guard.NavigationPolicy = null; }
            });

            if (b is BackgroundAgentBrowser tabbed)
                await Case("pages (tabs): the windows a page opens are listed, switched to and closed; a page whose website is now refused is not switched to; main stays", async () =>
                {
                    await Open();
                    Expect("/help");
                    await Act("click", El(await Observe(), "Open help", "link"));
                    var followed = await Until(() => b.CurrentUrl == site.Url + "help", 15);
                    var tabs = await tabbed.TabsAsync();
                    var listed = tabs.Count == 2 && tabs.Any(t => t.Id == "main" && !t.Current) && tabs.Any(t => t.Id.StartsWith("popup", StringComparison.Ordinal) && t.Current && t.OpenedBy == "main" && t.Title == "Help");
                    var popup = tabs.FirstOrDefault(t => t.Id != "main")?.Id ?? "";
                    await tabbed.SwitchTabAsync("main", ct);
                    var onMain = b.CurrentUrl == site.Url && (await Observe()).Headings.Contains("Agent browser fixture") && b.OpenPages == 2;
                    await tabbed.SwitchTabAsync(popup, ct);
                    var onPopup = b.CurrentUrl == site.Url + "help" && (await Observe()).Headings.Contains("Help page");
                    // The policy now refuses the website: the page is not switched to (nothing is requested by a switch).
                    string refused;
                    var blockAll = new AgentPolicy { Mode = "unattended", BlockedSites = ["127.0.0.1"] };
                    tabbed.NavigationPolicy = AgentNavigationRules.For(() => blockAll, () => []);
                    try { await tabbed.SwitchTabAsync("main", ct); refused = "SWITCHED"; } catch (InvalidOperationException ex) { refused = ex.Message; }
                    finally { tabbed.NavigationPolicy = null; }
                    var stayed = b.CurrentUrl == site.Url + "help";
                    string unknown; try { await tabbed.SwitchTabAsync("popup99", ct); unknown = "SWITCHED"; } catch (InvalidOperationException ex) { unknown = ex.Message; }
                    string mainClose; try { await tabbed.CloseTabAsync("main", ct); mainClose = "CLOSED"; } catch (InvalidOperationException ex) { mainClose = ex.Message; }
                    await tabbed.CloseTabAsync(popup, ct);
                    var closed = await Until(() => b.OpenPages == 1, 5) && b.CurrentUrl == site.Url && (await tabbed.TabsAsync()).Count == 1;
                    return (followed && listed && onMain && onPopup && refused.Contains("is not used") && stayed && unknown.Contains("no open page") && mainClose.Contains("stays open") && closed,
                        $"followed {followed}; listed {listed} ({string.Join(", ", tabs.Select(t => $"{t.Id}{(t.Current ? "*" : "")} '{t.Title}' by {t.OpenedBy}"))}); switch to main {onMain}, back to {popup} {onPopup}; refused website: {AiProviders.Trim(refused, 90)} (stayed {stayed}); unknown: {AiProviders.Trim(unknown, 40)}; main: {AiProviders.Trim(mainClose, 50)}; closed {popup} → main current {closed}");
                });

            if (b is BackgroundAgentBrowser relaunching)
                await Case("the browser itself stops (its process ended): started again on the same profile and route, the page re-opened, nothing of the old browser left", async () =>
                {
                    await Open("second");
                    var oldDriver = relaunching.DriverProcessIdForChecks;
                    var oldProcesses = relaunching.BrowserProcessesForChecks().Select(p => (p.Id, Created: NetworkProbe.CreationTime(p.Id))).ToList();
                    var profileBefore = relaunching.ProfileDirectoryForChecks;
                    await relaunching.KillBrowserForChecksAsync();
                    string observeAfterKill;
                    try { await Observe(); observeAfterKill = "READ (WRONG)"; } catch (Exception ex) { observeAfterKill = ex.GetType().Name; }
                    Expect("/second");
                    var recovered = await b.RecoverAsync(site.Url + "second", ct);
                    var reopened = recovered && b.CurrentUrl == site.Url + "second" && (await Observe()).Headings.Contains("Second page");
                    var oldGone = oldProcesses.All(p => !BackgroundAgentBrowser.IsRunning(p.Id, p.Created));
                    var newDriver = relaunching.DriverProcessIdForChecks;
                    var inJob = newDriver is { } d && relaunching.InJobForChecks(d);
                    var filtered = relaunching.RedirectFiltersForChecks >= 2;
                    return (observeAfterKill != "READ (WRONG)" && reopened && oldGone && newDriver != oldDriver && inJob && relaunching.ProfileDirectoryForChecks == profileBefore && relaunching.RelaunchesForChecks == 1 && filtered,
                        $"after the kill: observation {observeAfterKill}; recovered {recovered}, page re-opened {reopened}; old processes all ended {oldGone} ({oldProcesses.Count}); new driver {newDriver} (was {oldDriver}) in the job {inJob}; same profile {relaunching.ProfileDirectoryForChecks == profileBefore}; relaunches {relaunching.RelaunchesForChecks}; redirect filter attached again {filtered}");
                });

            await Case("click, fill, select, check, uncheck, key Enter (page, frame and shadow root)", async () =>
            {
                await Open();
                var o = await Observe();
                await Act("fill", El(o, "Name", "textbox"), "Ada {{literal}}");
                await Act("select", El(o, "Destination"), "The Moon");
                await Act("check", El(o, "Subscribe"));
                await Act("click", El(o, "Save"));
                var after = await Observe();
                var saved = after.Text.Contains("saved:Ada {{literal}}|moon|true");
                await Act("uncheck", El(after, "Subscribe"));
                await Act("fill", El(after, "Frame input"), "inside the frame");
                await Act("click", El(after, "Shadow action"));
                var later = await Observe();
                var unchecked_ = Find(later, "Subscribe")?.Checked == false;
                var frameValue = Find(later, "Frame input")?.Value == "inside the frame";
                var shadow = later.Text.Contains("shadow clicked");
                var matches = await b.ElementMatchesAsync(El(later, "Save"));
                var stale = !await b.ElementMatchesAsync(El(o, "Save"));   // an element of an older observation is not current
                await b.HighlightAsync([El(later, "Save").Key, El(later, "Shadow action").Key], "AI", 300);
                await b.ScrollAsync(El(later, "Attachment").Key, 0); await b.ScrollAsync(null, 1);
                var shot = await b.ScreenshotAsync("view", ["#result"], ct);
                var full = await b.ScreenshotAsync("full", [], ct);
                var jpeg = shot is [0xFF, 0xD8, ..] && full is [0xFF, 0xD8, ..];
                var searches = site.Count("/search");
                await Act("fill", El(later, "Search"), "hello");
                Expect("/search");
                await Act("key", El(later, "Search"), "Enter");
                var keyed = await Until(() => b.CurrentUrl.Contains("/search?q=hello"), 10) && site.Count("/search") == searches + 1;
                return (saved && unchecked_ && frameValue && shadow && matches && stale && jpeg && keyed,
                    $"saved {saved}; unchecked {unchecked_}; frame fill {frameValue}; shadow click {shadow}; element match {matches}/stale refused {stale}; screenshots {shot?.Length ?? 0}/{full?.Length ?? 0} bytes JPEG {jpeg}; Enter submitted {keyed} ({b.CurrentUrl.Replace(site.Url, "/")})");
            });

            await Case("navigation and Back", async () =>
            {
                var watch = Stopwatch.StartNew(); var times = new List<string>();
                void Lap(string what) { times.Add($"{what} {watch.ElapsedMilliseconds} ms"); watch.Restart(); }
                await Open(); Lap("open");
                var o = await Observe();
                Expect("/second");
                await Act("click", El(o, "Second page", "link")); Lap("click link");
                var there = await Until(() => b.CurrentUrl == site.Url + "second", 10) && (await Observe()).Headings.Contains("Second page"); Lap("observe");
                var previous = await b.PreviousUrlAsync(); Lap("previous");
                await b.BackAsync(ct); Lap("back");
                var back = await Until(() => b.CurrentUrl == site.Url, 10);
                var home = (await Observe()).Headings.Contains("Agent browser fixture");
                return (there && previous == site.Url && back && home, $"at second {there}; previous {previous?.Replace(site.Url, "/")}; back at {b.CurrentUrl.Replace(site.Url, "/")} (page shown {home}); {string.Join(", ", times)}");
            });

            await Case("popup: the clicked link is followed, then Back closes it and returns to the opener", async () =>
            {
                await Open();
                var before = b.OpenPages;
                var o = await Observe();
                Expect("/help");
                await Act("click", El(o, "Open help", "link"));
                var followed = await Until(() => b.CurrentUrl == site.Url + "help", 15);
                var popup = await Observe();
                var pages = b.OpenPages;
                var previous = await b.PreviousUrlAsync();
                await b.BackAsync(ct);
                var returned = await Until(() => b.CurrentUrl == site.Url, 10);
                var opener = await Observe();
                var expectedPages = engine == "background" ? 2 : 1;   // the Studio follows a popup in its one tab
                return (followed && popup.Headings.Contains("Help page") && pages == expectedPages && previous == site.Url && returned && opener.Headings.Contains("Agent browser fixture") && b.OpenPages == before,
                    $"followed {followed} ({popup.Url.Replace(site.Url, "/")}); pages while open {pages}; previous {previous?.Replace(site.Url, "/")}; back at {b.CurrentUrl.Replace(site.Url, "/")}; pages after {b.OpenPages}");
            });

            await Case("popups the agent cannot follow safely: a form window, a script window, another website, a window opened later", async () =>
            {
                Func<Uri, string?> rule = u => u.Host == "127.0.0.1" ? null : "test rule: only 127.0.0.1";
                if (b is BackgroundAgentBrowser bgPolicy) bgPolicy.PopupPolicy = rule;
                if (b is BrowserAutomation.AiModeBrowser studioPolicy) studioPolicy.PopupPolicy = rule;
                var notes = new List<string>(); var pass = true;
                try
                {
                    // A form posting into a new window: the Studio refuses it (its POST would become a GET); the Background
                    // browser opens it as a real window, so the POST is sent once, and follows it.
                    await Open();
                    var forms = site.Count("/form-window");
                    await Act("click", El(await Observe(), "Open form window"));
                    await Task.Delay(1500, ct);
                    var formObservation = await Observe();
                    if (engine == "studio")
                    {
                        var refused = b.CurrentUrl == site.Url && site.Count("/form-window") == forms && formObservation.Messages.Any(m => m.Contains("not followed"));
                        pass &= refused; notes.Add($"form window refused {refused}, POSTs {site.Count("/form-window") - forms}");
                    }
                    else
                    {
                        Expect("/form-window");
                        var followed = b.CurrentUrl == site.Url + "form-window" && site.Count("/form-window") == forms + 1 && site.LastFormMethod == "POST";
                        await b.BackAsync(ct);
                        pass &= followed && b.CurrentUrl == site.Url; notes.Add($"form window followed with its POST {followed}, back to opener {b.CurrentUrl == site.Url}");
                    }
                    // A window a script opens after the click: Background follows it (opened by the current page right after
                    // the agent's click); the Studio follows only the address of a link the agent clicked.
                    await Open();
                    var scripts = site.Count("/script-window");
                    await Act("click", El(await Observe(), "Open script window"));
                    await Task.Delay(1500, ct);
                    var scriptObservation = await Observe();
                    if (engine == "studio")
                    {
                        var refused = b.CurrentUrl == site.Url && site.Count("/script-window") == scripts && scriptObservation.Messages.Any(m => m.Contains("not followed"));
                        pass &= refused; notes.Add($"script window refused {refused}");
                    }
                    else
                    {
                        Expect("/script-window");
                        var followed = b.CurrentUrl == site.Url + "script-window";
                        await b.BackAsync(ct);
                        pass &= followed && b.OpenPages == 1; notes.Add($"script window followed {followed}, closed by Back {b.OpenPages == 1}");
                    }
                    // A link to another website: refused by the task's website rules on both engines (never shown).
                    await Open();
                    await Act("click", El(await Observe(), "Open other site"));
                    await Task.Delay(2500, ct);
                    var otherObservation = await Observe();
                    // The Studio asks the rules before anything loads; the Background browser's window has already asked for its
                    // address (here it cannot be resolved), then it is closed by the rules or as not a web page.
                    var otherRefused = b.CurrentUrl == site.Url && b.OpenPages == 1 && otherObservation.Messages.Any(m => m.Contains("not followed") && (engine == "background" || m.Contains("test rule: only 127.0.0.1")));
                    pass &= otherRefused; notes.Add($"other website refused {otherRefused} ({otherObservation.Messages.FirstOrDefault(m => m.Contains("not followed"))})");
                    // Studio: the person clicks (not the agent) right after an agent action and the page opens a window: it is
                    // the person's, handled as the Studio handles any of theirs, and never refused or reported as the agent's.
                    if (b is BrowserAutomation.AiModeBrowser personStudio)
                    {
                        await Open();
                        var personPage = await Observe();
                        await b.SetActingAsync(true); await b.SetActingAsync(false);   // an agent action just ended
                        var refusedBefore = personStudio.OwnerForChecks.AiPopupsRefused;
                        var scriptsBefore = site.Count("/script-window");
                        // The person's input is read from Windows (keyboard focus in the browser, AutoWeaver in front); the
                        // check cannot type for real, so it stands in for that reading.
                        BrowserAutomation.PersonInputForChecks = () => true;
                        try
                        {
                            await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = El(personPage, "Open script window").Key, TimeoutMs = 4000, DelayMs = 0 }, ct);
                            await Task.Delay(1000, ct);
                        }
                        finally { BrowserAutomation.PersonInputForChecks = null; }
                        var personObservation = await Observe();
                        var personsOwn = personStudio.OwnerForChecks.AiPopupsRefused == refusedBefore && !personObservation.Messages.Any(m => m.Contains("not followed")) && site.Count("/script-window") == scriptsBefore;
                        pass &= personsOwn; notes.Add($"the person's window not taken over by AI Mode {personsOwn}");
                    }
                    // Studio: a page that fakes the person's activity (sets AutoWeaver's page variable, posts the old message)
                    // and then opens a window by script: no Windows input happened, so it is the page's window (refused),
                    // and the agent is not paused.
                    if (b is BrowserAutomation.AiModeBrowser fakeStudio)
                    {
                        await Open("fake-person");
                        var fakePage = await Observe();
                        var refusedBefore = fakeStudio.OwnerForChecks.AiPopupsRefused;
                        var windowsBefore = site.Count("/script-window");
                        await b.UserActedAsync();   // the starting point
                        await Act("click", El(fakePage, "Start"));
                        await Task.Delay(2000, ct);   // the page fakes the person's input, then opens its window, 0.8 s after the action
                        var acted = await b.UserActedAsync();
                        var fakeObservation = await Observe();
                        var refusedFake = fakeStudio.OwnerForChecks.AiPopupsRefused == refusedBefore + 1 && fakeObservation.Messages.Any(m => m.Contains("not followed")) && site.Count("/script-window") == windowsBefore;
                        pass &= refusedFake && !acted; notes.Add($"faked person activity: window refused {refusedFake}, agent paused {acted}");
                    }
                    // Background only: two windows in quick succession, one refused by the rules and one allowed: each gets its own decision
                    // (matched by address, whatever order they are reported in). The allowed one is followed; the refused
                    // one is closed and its address is never requested.
                    if (engine == "background" && b is BackgroundAgentBrowser twoWindows)
                    {
                        await Open();
                        var helps = site.Count("/help"); var denied = site.Count("/denied-window");
                        twoWindows.PopupPolicy = u => u.AbsolutePath == "/denied-window" ? "test rule: not this window" : u.Host == "127.0.0.1" ? null : "test rule: only 127.0.0.1";
                        // Chromium allows one window per click, so the two windows come from two clicks in quick succession.
                        var twoPage = await Observe();
                        await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = El(twoPage, "Open denied window").Key, TimeoutMs = 8000, DelayMs = 0 }, ct);
                        await b.RunStepAsync(new WorkflowStep { Kind = "click", Label = "AI Mode", Selector = El(twoPage, "Open help window").Key, TimeoutMs = 8000, DelayMs = 0 }, ct);
                        var followed = await Until(() => b.CurrentUrl == site.Url + "help", 15);
                        var twoObservation = await Observe();
                        var pages = b.OpenPages;
                        var refusedNotice = twoObservation.Messages.Any(m => m.Contains("test rule: not this window"));
                        await b.BackAsync(ct);
                        twoWindows.PopupPolicy = rule;
                        Expect("/help");
                        var both = followed && pages == 2 && refusedNotice && site.Count("/denied-window") == denied && site.Count("/help") == helps + 1 && b.OpenPages == 1;
                        pass &= both; notes.Add($"two windows: allowed one followed {followed} (pages {pages}), refused one told {refusedNotice}, its requests {site.Count("/denied-window") - denied}");
                    }
                    // Background only: a window the page opens 4.5 s after the agent's last action is not the agent's: closed.
                    if (engine == "background")
                    {
                        await Open("late-popup");
                        await Task.Delay(6000, ct);
                        var lateObservation = await Observe();
                        // Decided at its first request: the refused window never reached its address.
                        var lateRefused = b.CurrentUrl == site.Url + "late-popup" && b.OpenPages == 1 && lateObservation.Messages.Any(m => m.Contains("not opened in response")) && site.Count("/late") == 0;
                        pass &= lateRefused; notes.Add($"late window closed before any request {lateRefused} (requests {site.Count("/late")})");
                    }
                }
                finally
                {
                    if (b is BackgroundAgentBrowser bgReset) bgReset.PopupPolicy = null;
                    if (b is BrowserAutomation.AiModeBrowser studioReset) studioReset.PopupPolicy = null;
                }
                return (pass, string.Join("; ", notes));
            });

            await Case("downloads: allowed file saved with correct bytes; .exe, over-size and an over-size stream of unknown size refused, nothing written anywhere", async () =>
            {
                var folder = Path.Combine(work, engine, "downloads"); Directory.CreateDirectory(folder);
                var saved = new ConcurrentQueue<string>(); var refused = new ConcurrentQueue<(AiModeDownload, string)>();
                string? Admit(AiModeDownload d) => d.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "blocked file type (.exe)" : d.Bytes > 2000 ? $"larger than 2,000 bytes ({d.Bytes:N0})" : null;
                using (b.CaptureDownloads(folder, Admit, saved.Enqueue, (d, r) => refused.Enqueue((d, r))))
                {
                    await Open();
                    var o = await Observe();
                    Expect("/files/" + site.Report);
                    await Act("click", El(o, "Download report"));
                    var gotFile = await Until(() => !saved.IsEmpty, 15);
                    var bytesOk = gotFile && File.ReadAllBytes(saved.First()).SequenceEqual(site.ReportBytes);
                    Expect("/files/" + site.Tool);
                    await Act("click", El(o, "Download tool"));
                    var exeRefused = await Until(() => refused.Any(r => r.Item1.FileName.EndsWith(".exe")), 15);
                    Expect("/files/" + site.Big);
                    await Act("click", El(o, "Download archive"));
                    var bigRefused = await Until(() => refused.Any(r => r.Item1.FileName.EndsWith(".bin") && r.Item1.FileName.StartsWith("big")), 15);
                    // A stream of unknown size (no Content-Length, chunked, slow): cancelled while it streams.
                    Expect("/files/" + site.Stream);
                    site.ResetStream();
                    // The largest file in the browser's temporary download folders while the stream runs: what reached the disk.
                    long largestTemporary = 0;
                    using var sampling = new CancellationTokenSource();
                    var sampler = Task.Run(async () =>
                    {
                        while (!sampling.IsCancellationRequested)
                        {
                            foreach (var f in tempDownloadFolders().Where(Directory.Exists).SelectMany(d => SafeFiles(d))) { try { largestTemporary = Math.Max(largestTemporary, new FileInfo(f).Length); } catch (Exception) { } }
                            try { await Task.Delay(50, sampling.Token); } catch (OperationCanceledException) { }
                        }
                    });
                    await Act("click", El(o, "Download stream"));
                    var streamRefused = await Until(() => refused.Any(r => r.Item1.FileName.StartsWith("stream")), 20);
                    var streamEnded = await Until(() => site.StreamEnded, 20);
                    sampling.Cancel(); await sampler;
                    var cancelledWhileStreaming = streamRefused && site.StreamAborted && site.StreamSent < site.StreamTotal / 2 && largestTemporary <= site.StreamSent;
                    await Task.Delay(1500, ct);   // anything still being written would appear now
                    var userDownloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    var places = new[] { folder, userDownloads }.Concat(profileFolders()).Where(Directory.Exists).ToArray();
                    var leaked = places.SelectMany(p => SafeFiles(p)).Where(f => { var n = Path.GetFileName(f); return n.Contains(site.Tool) || n.Contains(site.Big) || n.Contains(site.Stream); }).ToList();
                    // Playwright keeps downloads under random names in its own temporary folder: compare contents there.
                    leaked.AddRange(tempDownloadFolders().Where(Directory.Exists).SelectMany(p => SafeFiles(p)).Where(f => { try { var n = new FileInfo(f).Length; return (n == site.Exe.Length && File.ReadAllBytes(f).SequenceEqual(site.Exe)) || (n == site.BigBytes.Length && File.ReadAllBytes(f).SequenceEqual(site.BigBytes)); } catch (Exception) { return false; } }));
                    var inFolder = Directory.GetFiles(folder);
                    return (gotFile && bytesOk && exeRefused && bigRefused && streamRefused && cancelledWhileStreaming && leaked.Count == 0 && inFolder.Length == 1,
                        $"saved {saved.Count} ({(bytesOk ? "bytes match" : "BYTES DIFFER")}); refused: {string.Join("; ", refused.Select(r => $"{r.Item1.FileName} ({r.Item2})"))}; stream: sent {site.StreamSent:N0} of {site.StreamTotal:N0} bytes before the browser cancelled it (aborted {site.StreamAborted}, ended {streamEnded}), largest temporary file {largestTemporary:N0} bytes; files in task folder {inFolder.Length}; leaked {leaked.Count} {string.Join(",", leaked.Take(3))}; searched {places.Length} folders + browser temp download folders");
                }
            });

            await Case("upload: a file set on a file input (page and same-origin frame), no file dialog", async () =>
            {
                var upload = Path.Combine(work, engine, $"aw-upload-{Guid.NewGuid():N}.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(upload)!);
                var marker = "upload-marker-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(upload, marker);
                await Open();
                var o = await Observe();
                var missing = await b.SetFileAsync(El(o, "Attachment"), upload + ".missing", ct);
                var set = await b.SetFileAsync(El(o, "Attachment"), upload, ct);
                var frameSet = await b.SetFileAsync(El(o, "Frame attachment"), upload, ct);
                var afterFrame = await Observe();
                var frameShows = Find(afterFrame, "Frame file: " + Path.GetFileName(upload)) != null;
                Expect("/upload");
                await Act("click", El(afterFrame, "Upload"));
                var posted = await Until(() => site.LastUpload.Contains(marker), 10);
                return (missing != null && set == null && frameSet == null && frameShows && posted,
                    $"missing file refused: {missing}; page input {(set ?? "set")}; frame input {(frameSet ?? "set")}, frame sees the file {frameShows}; server received the file {posted}");
            });

            await Case("renderer crash: RecoverAsync opens the page again and the browser is usable", async () =>
            {
                await Open();
                await Observe();
                await crash();
                string failed;
                try { await Observe(); failed = "observation still worked (NOT EXPECTED)"; }
                catch (Exception ex) { failed = ex.GetType().Name; }
                var visits = site.Count("/");
                var recoverClock = Stopwatch.StartNew();
                Expect("/");
                var recovered = await b.RecoverAsync(site.Url + "?after-crash=1", ct);
                var recoverMs = recoverClock.ElapsedMilliseconds;
                var o = await Observe();
                var usable = o.Headings.Contains("Agent browser fixture") && b.CurrentUrl.StartsWith(site.Url) && site.Count("/") == visits + 1;
                await Act("click", El(o, "Save"));
                var acted = (await Observe()).Text.Contains("saved:");
                // The recovered page is wired exactly once: one download gives one file.
                var folder = Path.Combine(work, engine, "after-crash"); Directory.CreateDirectory(folder);
                var saved = new ConcurrentQueue<string>();
                using (b.CaptureDownloads(folder, _ => null, saved.Enqueue, (_, _) => { }))
                {
                    Expect("/files/" + site.Report);
                    await Act("click", El(await Observe(), "Download report"));
                    await Until(() => !saved.IsEmpty, 15); await Task.Delay(1500, ct);
                }
                var once = saved.Count == 1 && Directory.GetFiles(folder).Length == 1;
                return (!failed.StartsWith("observation still") && recovered && usable && acted && once && b.OpenPages == 1,
                    $"after the crash: {failed}; RecoverAsync {recovered} in {recoverMs} ms; page usable {usable}; click works {acted}; a download afterwards saved {saved.Count} time(s); pages {b.OpenPages}");
            });

            await Case("protected route lost mid-task: every action is refused and nothing reaches the website", async () =>
            {
                requireRoute(true);
                try
                {
                    route.UseUpstream(relayProxy);
                    using var hold = route.HoldProtectedRoute();
                    await Open();
                    var o = await Observe();
                    var startedOk = (await Observe()).Headings.Contains("Agent browser fixture");
                    var before = site.Total;
                    route.UseDirect();   // what a VPN disconnect does
                    var mode = route.Mode;
                    var refusals = new List<string>();
                    async Task Refused(string what, Func<Task> act) { try { await act(); refusals.Add(what + " RAN"); } catch (InvalidOperationException ex) when (ex.Message.Contains("protected route")) { refusals.Add(what + " refused"); } }
                    await Refused("navigate", () => b.NavigateAsync(site.Url + "second", ct));
                    await Refused("click", () => Act("click", El(o, "Second page", "link")));
                    await Refused("back", () => b.BackAsync(ct));
                    var recover = await b.RecoverAsync(site.Url, ct);
                    var file = await b.SetFileAsync(El(o, "Attachment"), typeof(MainWindow).Assembly.Location, ct);
                    var gatewayShown = b.Gateway;
                    await Task.Delay(2000, ct);
                    var reached = site.Total - before;
                    route.UseUpstream(relayProxy);   // the route is back
                    await Open("second");
                    var works = (await Observe()).Headings.Contains("Second page");
                    return (startedOk && mode == BrowserProxyMode.Blocked && refusals.All(r => r.EndsWith("refused")) && !recover && file != null && gatewayShown == null && reached == 0 && works,
                        $"route after UseDirect while held: {mode}; {string.Join(", ", refusals)}; recover {recover}; upload: {file}; Gateway {(gatewayShown == null ? "withheld" : "SHOWN")}; requests that reached the website {reached}; works again after the route is back {works}");
                }
                finally { requireRoute(false); }
            });

            await Case("every link and file fetched exactly once (no prefetch or repeated request)", () =>
            {
                var now = site.Snapshot();
                var differences = new List<string>();
                foreach (var path in now.Keys.Union(counts.Keys).Where(p => p != "/favicon.ico" && p != "/frame" && p != "/late" && !p.StartsWith("/p/", StringComparison.Ordinal)))
                {
                    var n = now.GetValueOrDefault(path) - counts.GetValueOrDefault(path);
                    var want = expected.GetValueOrDefault(path);
                    if (path == "/" ? n < want : n != want) differences.Add($"{path}: {n} request(s), {want} asked");
                }
                var prefetch = site.Prefetches;
                return Task.FromResult((differences.Count == 0 && prefetch == 0, $"{expected.Values.Sum()} requests asked for; differences: {(differences.Count == 0 ? "none" : string.Join("; ", differences))}; prefetch requests (Purpose/Sec-Purpose) {prefetch}"));
            });
        }

        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        var windowClosed = false;
        window.Closed += (_, _) => windowClosed = true;
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;

            // ---------------------------------------------------------------- Studio
            try
            {
                engine.Proxy.UseDirect();
                window._browserSettings.MouseMode = MouseModes.BrowserOnly;
                var studio = new BrowserAutomation.AiModeBrowser(engine);
                var studioClock = Stopwatch.StartNew();
                await RunCases("studio", studio, () => studio.CrashPageForChecksAsync(), () => [AppPaths.DataRoot], () => [], on => studio.RequireProtectedRoute = on, engine.Proxy);
                engine.Proxy.UseDirect();
                if (Wanted("workflow"))
                {
                    var clock = Stopwatch.StartNew();
                    Workflow PopupFlow() => new() { Name = "popup check", StartUrl = site.Url, Steps = new() { new WorkflowStep { Kind = "click", Label = "Open the window", Selector = "#sw", TimeoutMs = 8000, DelayMs = 0 }, new WorkflowStep { Kind = "wait", Label = "Wait", DelayMs = 1500 } } };
                    // Unattended (scheduled) run: the popup fails the step with the reason; the run never waits for a person.
                    string unattended;
                    engine.UnattendedRun = true;
                    try
                    {
                        await engine.NavigateAsync(site.Url);
                        var replay = engine.ReplayAsync(PopupFlow(), new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None);
                        if (await Task.WhenAny(replay, Task.Delay(30000)) != replay) { engine.Stop(); unattended = "STALLED"; try { await replay; } catch (Exception) { } }
                        else { try { await replay; unattended = "completed (NOT EXPECTED)"; } catch (Exception ex) { unattended = ex.Message.Contains(BrowserAutomation.UnattendedPopupReason) ? "failed with the reason" : "failed: " + AiProviders.Trim(ex.Message, 100); } }
                    }
                    finally { engine.UnattendedRun = false; }
                    // Interactive run: unchanged, the run pauses for the person (stopped here).
                    await engine.NavigateAsync(site.Url);
                    var interactive = engine.ReplayAsync(PopupFlow(), new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None);
                    var paused = await UntilAsync(() => engine.IsPaused, 20);
                    engine.Stop();
                    try { await interactive.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
                    Result("studio", "workflow run: a website popup fails an unattended run's step with the reason (never waits); an interactive run still pauses",
                        unattended == "failed with the reason" && paused && !engine.IsRunning, $"unattended: {unattended}; interactive paused {paused}; {clock.ElapsedMilliseconds} ms");

                    // A download that opens its own window: saved, and the window's requests are observed (linked to the step).
                    clock.Restart();
                    var folder = Path.Combine(work, "studio-popup-download");
                    var flow = new Workflow { Name = "download window", StartUrl = site.Url, Steps = new() { new WorkflowStep { Kind = "downloadFile", Label = "Report in a window", Selector = "#popdl", TimeoutMs = 15000, DelayMs = 0, Download = new() { Folder = folder, FileName = "report.{ext}", AllowedExtensions = { "csv" } } } } };
                    var options = new ReplayOptions { UseWindowsCursor = false, Speed = 3 };
                    string runError = "";
                    var seqBefore = engine.Observations.Requests().Select(r => r.Seq).DefaultIfEmpty(0).Max();
                    try { await engine.NavigateAsync(site.Url); await engine.ReplayAsync(flow, options, CancellationToken.None); } catch (Exception ex) { runError = ex.Message; }
                    var savedFile = Directory.Exists(folder) ? Directory.GetFiles(folder, "report*.csv").FirstOrDefault() : null;
                    var seen = engine.Observations.Requests().Where(r => r.Seq > seqBefore && r.Url.Contains("/files/" + site.Report)).ToList();
                    // The file is fetched only by the hidden window: before its observer, no request for it was recorded at all.
                    var inWindow = seen.Count > 0 && seen.All(r => r.Page != "main");
                    Result("studio", "workflow run: a download that opens its own window is saved, and that window's requests are observed",
                        savedFile != null && File.ReadAllBytes(savedFile).SequenceEqual(site.ReportBytes) && inWindow,
                        $"saved {(savedFile != null ? Path.GetFileName(savedFile) : "nothing")} {runError}; requests for the file observed {seen.Count} (pages: {string.Join(",", seen.Select(r => r.Page).Distinct())}); {clock.ElapsedMilliseconds} ms");
                }
                if (Wanted("relay listener"))
                {
                    // Review R1: the Studio's relay keeps the person's browsing working when its listener fails: opened again
                    // on the same address (no restart), or, when that address is lost, the browser is restarted on a new relay.
                    var clock = Stopwatch.StartNew();
                    var logged = new ConcurrentQueue<string>();
                    Action<string> listen = line => logged.Enqueue(line);
                    engine.Log += listen;
                    try
                    {
                        var policyRelay = engine.AiRelayForChecks;
                        string Loads(string page) => engine.CurrentUrl == site.Url + page ? "loads" : "DOES NOT LOAD (" + engine.CurrentUrl + ")";
                        policyRelay?.KillListenerForChecks(portLost: false);
                        await Task.Delay(800);
                        string same;
                        try { await engine.NavigateAsync(site.Url + "second"); same = Loads("second"); } catch (Exception ex) { same = "FAILED: " + ex.Message; }
                        var reopened = policyRelay is { Alive: true, Restarts: 1 } && ReferenceEquals(engine.AiRelayForChecks, policyRelay);
                        // The address lost: the browser is replaced at once (even though this check holds it) on a new relay.
                        var startsBefore = window.StudioLifecycle.Starts;
                        policyRelay?.KillListenerForChecks(portLost: true);
                        var released = await UntilAsync(() => engine.AiRelayForChecks is { } next && !ReferenceEquals(next, policyRelay) && window.StudioBrowserRunning && engine.IsStarted, 45);
                        var lifecycleBefore = $"lifecycle {window.StudioLifecycle.State}, leases {window.StudioLifecycle.Leases}";
                        string replaced;
                        try { await engine.NavigateAsync(site.Url + "help"); replaced = Loads("help"); }
                        catch (Exception ex) { replaced = "FAILED: " + ex.Message; }
                        var fresh = engine.AiRelayForChecks;
                        var told = logged.Any(l => l.Contains("lost its connection relay"));
                        _ = startsBefore;
                        Result("studio", "proxy relay listener fails: opened again on the same address (browsing goes on); address lost: a new relay and browser, the person told",
                            same == "loads" && reopened && released && replaced == "loads" && fresh != null && !ReferenceEquals(fresh, policyRelay) && fresh.Alive && told,
                            $"same address: page {same}, restarts {policyRelay?.Restarts}, same relay {reopened}; address lost: browser released {released} ({lifecycleBefore}), page {replaced}, new relay {fresh != null && !ReferenceEquals(fresh, policyRelay)} (port {fresh?.Port} vs {policyRelay?.Port}), person told {told}; {clock.ElapsedMilliseconds} ms");
                    }
                    finally { engine.Log -= listen; }
                }
                Info($"studio: the Studio browser belongs to the window (released by its lifecycle when idle); its adapter starts no browser of its own, so the zero-idle-browser case applies to the Background engine. Studio cases took {studioClock.Elapsed.TotalSeconds:0.0} s; popups followed in the tab {engine.AiPopupsFollowed}, refused {engine.AiPopupsRefused}");
            }
            catch (Exception ex) { Result("studio", "harness", false, ex.GetType().Name + ": " + ex.Message); }

            // ---------------------------------------------------------------- Background
            try
            {
                using var gateway = new BrowserProxyGateway();
                gateway.Start(); gateway.UseUpstream(relayProxy);
                var log = new ConcurrentQueue<string>();
                if (Wanted("proxy"))
                {
                    var clock = Stopwatch.StartNew();
                    var before = NetworkProbe.Descendants().Select(p => p.Id).ToHashSet();
                    var unused = new TcpListener(IPAddress.Loopback, 0); unused.Start(); var freePort = ((IPEndPoint)unused.LocalEndpoint).Port; unused.Stop();
                    using var direct = new BrowserProxyGateway(); direct.Start(); direct.UseDirect();
                    using var blocked = new BrowserProxyGateway(); blocked.Start(); blocked.Block();
                    var bad = new (string Label, BackgroundAgentBrowserOptions Options)[]
                    {
                        ("no gateway", new()), ("not an address", new() { ProxyServer = "not an address" }), ("10.20.30.40:8080", new() { ProxyServer = "http://10.20.30.40:8080" }),
                        ("192.168.1.1", new() { ProxyServer = "http://192.168.1.1:" + gateway.Port }), ("socks5 scheme", new() { ProxyServer = $"socks5://127.0.0.1:{gateway.Port}" }),
                        ("https scheme", new() { ProxyServer = $"https://127.0.0.1:{gateway.Port}" }), ("user info", new() { ProxyServer = $"http://user:secret@127.0.0.1:{gateway.Port}" }),
                        ("localhost", new() { ProxyServer = $"http://localhost:{gateway.Port}" }), ("a port nobody of this process listens on", new() { ProxyServer = $"http://127.0.0.1:{freePort}" }),
                        ("the right address but not the gateway object (route cannot be watched)", new() { ProxyServer = gateway.ProxyUri }),
                        ("a gateway on the direct route", new() { Gateway = direct }), ("a gateway that is blocked", new() { Gateway = blocked }),
                        ("a gateway with another gateway's address", new() { Gateway = gateway, ProxyServer = direct.ProxyUri }),
                    };
                    var outcomes = new List<string>(); var refusedAll = true;
                    foreach (var (label, options) in bad)
                    {
                        try { await using var wrongly = await BackgroundAgentBrowser.StartAsync(options, CancellationToken.None); refusedAll = false; outcomes.Add($"{label}: STARTED"); }
                        catch (InvalidOperationException ex) { outcomes.Add($"{label} → {ex.Message.Split(". ")[0]}"); }
                        catch (Exception ex) { refusedAll = false; outcomes.Add($"{label}: {ex.GetType().Name}"); }
                    }
                    // The installed Edge (not network-isolated) is never used by the agent: simulated by clearing the private browser.
                    var executable = typeof(EngineBootstrap).GetProperty(nameof(EngineBootstrap.BrowserExecutable))!;
                    var privateBrowser = executable.GetValue(null);
                    try
                    {
                        executable.GetSetMethod(true)!.Invoke(null, [null]);
                        try { await using var wrongly = await BackgroundAgentBrowser.StartAsync(new() { Gateway = gateway }, CancellationToken.None); refusedAll = false; outcomes.Add("installed Edge: STARTED"); }
                        catch (InvalidOperationException ex) when (ex.Message == BackgroundAgentBrowser.NotIsolatedMessage) { outcomes.Add("installed Edge → refused (not network-isolated)"); }
                    }
                    finally { executable.GetSetMethod(true)!.Invoke(null, [privateBrowser]); }
                    var started = NetworkProbe.Descendants().Where(p => !before.Contains(p.Id)).ToList();
                    var noSecret = !string.Join(" ", outcomes).Contains("secret");
                    Result("background", "fail closed before any browser starts: anything but this process's gateway on a protected route, and the installed Edge, are refused", refusedAll && started.Count == 0 && noSecret && gateway.Mode == BrowserProxyMode.Upstream,
                        $"{bad.Length + 1} refused: {string.Join(" | ", outcomes)}; new processes {started.Count}; password never shown {noSecret}; {clock.ElapsedMilliseconds} ms");
                }
                var startClock = Stopwatch.StartNew();
                var bg = await BackgroundAgentBrowser.StartAsync(new() { Gateway = gateway, ArtifactsDirectory = Path.Combine(work, "background", "artifacts"), Log = log.Enqueue }, CancellationToken.None);
                var startMs = startClock.ElapsedMilliseconds;
                long peakPrivate = 0; int peakProcesses = 0;
                void Sample()
                {
                    long sum = 0; var procs = bg.BrowserProcessesForChecks();
                    foreach (var p in procs) { try { using var process = Process.GetProcessById(p.Id); sum += process.PrivateMemorySize64; } catch (Exception) { } }
                    peakPrivate = Math.Max(peakPrivate, sum); peakProcesses = Math.Max(peakProcesses, procs.Count);
                }
                var tracked = new List<(int Id, long? Created, string Name)>();
                var profile = bg.ProfileDirectoryForChecks;
                var tempRoot = Path.GetTempPath();
                var inJob = 0; var procCount = 0;
                try
                {
                    Sample();
                    await RunCases("background", bg, () => bg.CrashPageForChecksAsync(), () => [profile],
                        () => Directory.GetDirectories(tempRoot, "playwright-artifacts-*"), _ => { }, gateway);
                    Sample();
                    if (Wanted("relaunch"))
                    {
                        // A task in progress when the Background browser itself stops: the runtime's recovery starts it again,
                        // the task resumes from its record on the re-opened page, and the consequential submission is not repeated.
                        var clock = Stopwatch.StartNew();
                        var postsBefore = site.RegisterPosts; var relaunchesBefore = bg.RelaunchesForChecks;
                        var killed = false; var typed = false; var clicked = false; string killNote = "";
                        await bg.NavigateAsync(site.Url + "p/signup", CancellationToken.None);
                        var model = new ScriptedAgentModel(s =>
                        {
                            if (site.RegisterPosts > postsBefore && !killed)
                            {
                                killed = true;
                                try { Task.Run(() => bg.KillBrowserForChecksAsync()).GetAwaiter().GetResult(); killNote = "killed"; } catch (Exception ex) { killNote = "kill failed: " + ex.Message; }
                                return Call("wait", new { seconds = 1 });
                            }
                            if (s.Has("Account created")) return Done("completed", "The account was created.", ("page_text", "Account created"));
                            if (!typed && s.Id("Full name") is { } name) { typed = true; return Type(name, "Sam Taylor"); }
                            if (typed && !clicked && s.Id("Create account") is { } create) { clicked = true; return Click(create, consequential: true); }
                            return clicked ? Call("wait", new { seconds = 1 }) : null;
                        });
                        // Check-only: the scripted stand-in model (and nothing else) is qualified, and the record counts only in an
                        // isolated check process (QualifyForChecks refuses outside one; the app ignores test-only records).
                        AgentModelGate.QualifyForChecks(new AiAgent { Provider = "openai", Model = "stand-in" }, "agent browser check: scripted stand-in (browser restarted mid-task)");
                        var host = new BenchmarkHost { Decide = _ => new(AgentApprovalChoice.ApproveOnce) };
                        var task = new AgentTask { Goal = "Create an account for Sam Taylor on this page.", Policy = new AgentPolicy { Mode = "askFirst" }, Engine = "background" };
                        var runtime = new AutonomousAgentRuntime(task, new AiAgent { Name = "stand-in", Provider = "openai", Model = "stand-in", MaxOutputTokens = 1500 }, model, bg, host) { RetryDelay = _ => TimeSpan.Zero };
                        host.Runtime = runtime;
                        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                        string runError = "";
                        try { await runtime.RunAsync(limit.Token); } catch (Exception ex) { runError = ex.GetType().Name + ": " + AiProviders.Trim(ex.Message, 120); }
                        var record = runtime.State;
                        var posts = site.RegisterPosts - postsBefore;
                        Result("background", "a task in progress when the Background browser stops: started again, the task resumes from its record, the submission is not repeated",
                            killNote == "killed" && bg.RelaunchesForChecks == relaunchesBefore + 1 && posts == 1 && record.Status == AgentTaskStatus.CompletedVerified && record.BrowserRecoveries >= 1 && runError.Length == 0,
                            $"{killNote}; relaunches {bg.RelaunchesForChecks}; submissions {posts}; status {record.Status} ({AiProviders.Trim(record.StatusReason, 100)}); browser recoveries in the record {record.BrowserRecoveries}; approvals asked {host.Asked.Count}; actions: {AiProviders.Trim(string.Join(" | ", record.Actions.Take(5).Select(a => a.Summary + " → " + a.Decision + " " + AiProviders.Trim(a.Result, 50))), 400)}; {runError}; {clock.ElapsedMilliseconds} ms");
                    }
                    if (bg.DriverProcessIdForChecks is { } driver) tracked.Add((driver, NetworkProbe.CreationTime(driver), "driver"));
                    foreach (var p in bg.BrowserProcessesForChecks()) { tracked.Add((p.Id, NetworkProbe.CreationTime(p.Id), p.Name)); if (p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) continue; procCount++; if (bg.InJobForChecks(p.Id)) inJob++; }
                    if (bg.DriverProcessIdForChecks is { } d2 && bg.InJobForChecks(d2)) inJob++;
                    Info($"background: browser start {startMs} ms; {peakProcesses} browser processes; peak private bytes of the browser processes during the session {peakPrivate / 1048576.0:0} MB; engine log: {string.Join(" | ", log.Where(l => !l.StartsWith("Engine:")).Take(10))}");
                }
                finally
                {
                    var disposeClock = Stopwatch.StartNew();
                    await bg.DisposeAsync();
                    var disposeMs = disposeClock.ElapsedMilliseconds;
                    bool Alive((int Id, long? Created, string Name) p) => BackgroundAgentBrowser.IsRunning(p.Id, p.Created);
                    var gone = Stopwatch.StartNew();
                    while (tracked.Any(Alive) && gone.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);
                    var left = tracked.Where(Alive).ToList();
                    if (left.Count > 0) Info("still running after DisposeAsync: " + string.Join(", ", left.Select(l => $"{l.Name} (PID {l.Id})")));
                    if (Wanted("dispose"))
                        Result("background", "DisposeAsync: every process this browser started has exited, its temporary profile is deleted and the route hold released (zero idle browser)",
                            tracked.Count >= 2 && left.Count == 0 && !Directory.Exists(profile) && !gateway.ProtectedRouteHeld,
                            $"{tracked.Count} processes tracked by PID ({string.Join(", ", tracked.GroupBy(t => t.Name).Select(g => $"{g.Count()} {g.Key}"))}); ended after closing (not exited by themselves within 5 s): {bg.ProcessesEndedForChecks}; still running {left.Count}; dispose {disposeMs} ms, all gone {gone.ElapsedMilliseconds} ms after; profile deleted {!Directory.Exists(profile)}; route still held {gateway.ProtectedRouteHeld}");
                }
                if (Wanted("job"))
                {
                    // What happens if AutoWeaver itself ends: Windows closes the job handle and every process in it ends.
                    var clock = Stopwatch.StartNew();
                    await using var second = await BackgroundAgentBrowser.StartAsync(new() { Gateway = gateway }, CancellationToken.None);
                    await second.NavigateAsync(site.Url, CancellationToken.None);
                    var own = second.BrowserProcessesForChecks().Select(p => (p.Id, Created: NetworkProbe.CreationTime(p.Id), p.Name)).ToList();
                    if (second.DriverProcessIdForChecks is { } driver) own.Add((driver, NetworkProbe.CreationTime(driver), "driver"));
                    // conhost.exe is the driver's console host: Windows creates it outside the job (it ends with its console).
                    var allInJob = own.Where(p => !p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)).All(p => second.InJobForChecks(p.Id));
                    second.CloseJobForChecks();
                    var ended = await UntilAsync(() => !own.Any(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created)), 10);
                    var disposed = await second.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60)).ContinueWith(t => t.IsCompletedSuccessfully);
                    Result("background", "kill-on-close job: the driver and every browser process are in it, and all end when its handle closes (as when AutoWeaver ends)",
                        procCount > 0 && inJob == procCount + 1 && allInJob && ended && disposed,
                        $"first browser: {inJob} of {procCount + 1} processes in the job (the driver's console host is not, by Windows' design, and ends with it); second browser: {own.Count} processes, all in the job {allInJob}; all ended after the handle closed {ended}; DisposeAsync afterwards completed {disposed}; {clock.ElapsedMilliseconds} ms");
                }
            }
            catch (Exception ex) { Result("background", "harness", false, ex.GetType().Name + ": " + ex.Message); }

            // ---------------------------------------------------------------- parity
            if (signatures.TryGetValue("studio", out var s) && signatures.TryGetValue("background", out var g))
            {
                var differences = s.Zip(g).Where(p => p.First != p.Second).Select(p => $"studio '{p.First}' vs background '{p.Second}'").ToList();
                Result("both", "observation parity: the same element list (roles, names, frames, shadow roots, states) on both engines", s.SequenceEqual(g),
                    $"{s.Count} vs {g.Count} elements; {(differences.Count == 0 && s.Count == g.Count ? "identical" : string.Join(" || ", differences.Take(4)))}");
            }

            // ---------------------------------------------------------------- the AI Mode panel (Agent mode, Background engine)
            if (Wanted("panel"))
            {
                var stand = new AiAgent { Name = "stand-in", Provider = "openai", Model = "stand-in", MaxOutputTokens = 1500 };
                AgentModelGate.QualifyForChecks(stand, "agent browser check: scripted stand-in (0.19.1 strict gate)");
                new AiAgentStore().Save(new AiAgentSettings { Agents = { stand }, DefaultAgentId = stand.Id });
                new AiModeSettings { AgentId = stand.Id, AgentPolicy = Policy("unattended", sites: ["127.0.0.1"]) }.Save();
                var steps = 0;
                AiModePanel.ProviderForChecks = new ScriptedAgentModel(_ => Go(site.Url + "step?n=" + Interlocked.Increment(ref steps)));
                AiModePanel.BackgroundBrowserForChecks = null;
                var panel = window.AiMode;
                if (window.AiModeHost.Visibility != Visibility.Visible) window.AiMode_Click(window, new RoutedEventArgs());
                panel.SelectAgentForChecks(stand.Id);
                panel.UseAgentModeForChecks();
                panel.EngineChoiceForChecks = "background";
                List<NetworkProbe.Proc> NewBrowsers(HashSet<int> before) => NetworkProbe.Descendants().Where(p => !before.Contains(p.Id) && p.Name.StartsWith("chrome", StringComparison.OrdinalIgnoreCase)).ToList();
                try
                {
                    // A task with a direct route never starts.
                    engine.Proxy.UseDirect();
                    var tasksBefore = AgentTaskStore.List(50).Count;
                    await panel.SendAgentForChecks("Open the step pages (no route).");
                    var refusedDirect = panel.AgentRuntimeForChecks == null && panel.StatusLineForChecks == AiModePanel.NoProtectedRouteMessage && site.Count("/step") == 0;
                    Result("background", "panel: an Agent task on the Background engine does not start while the route is direct", refusedDirect, $"status '{panel.StatusLineForChecks}'; steps {site.Count("/step")}");

                    // Route lost mid-task (the VPN turned off): paused at once, nothing more reaches the website; the VPN state
                    // says an agent task holds the route; the panel offers Stop; when the task ends the direct route applies.
                    engine.Proxy.UseUpstream(relayProxy);
                    var before = NetworkProbe.Descendants().Select(p => p.Id).ToHashSet();
                    var clock = Stopwatch.StartNew();
                    var run = panel.SendAgentForChecks("Open the step pages one after another.");
                    var running = await UntilAsync(() => site.Count("/step") >= 3, 60);
                    var browsers = NewBrowsers(before).Select(p => (p.Id, Created: NetworkProbe.CreationTime(p.Id))).ToList();
                    engine.Vpn.Disconnect(blockTraffic: false);   // the person turns the VPN off: they ask for the direct route
                    var mode = engine.Proxy.Mode;
                    var vpnState = engine.Vpn.State; var heldByAgent = engine.Vpn.HeldByAgent;
                    var atSwitch = site.Count("/step");
                    await Task.Delay(500);
                    var settled = site.Count("/step");
                    var paused = await UntilAsync(() => panel.AgentRuntimeForChecks?.IsPaused == true && panel.AgentRouteLostForChecks > 0, 10);
                    var boxShown = await UntilAsync(() => panel.RouteBoxTextForChecks.Contains(AiModePanel.DirectDeferredNote), 5);
                    await Task.Delay(4000);
                    var after = site.Count("/step");
                    var stopButton = panel.RouteStopButtonForChecks;
                    var stoppedByButton = false;
                    if (stopButton != null) { await PressAsync(stopButton, "Stop the agent task to browse directly"); stoppedByButton = true; }
                    try { await run.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception) { }
                    var gone = await UntilAsync(() => !browsers.Any(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created)), 10);
                    var directApplied = await UntilAsync(() => engine.Proxy.Mode == BrowserProxyMode.Direct && engine.Vpn.State == BrowserVpnState.Direct, 10);
                    var announced = panel.Transcript.Any(t => t.Contains("the direct connection you chose is now in use"));
                    Result("background", "panel: VPN turned off mid-task: the gateway blocks instead of going direct, the task pauses, nothing reaches the website; Stop applies the person's direct route",
                        running && mode == BrowserProxyMode.Blocked && vpnState == BrowserVpnState.Blocked && heldByAgent && paused && boxShown && after == settled && settled - atSwitch <= 1 && stoppedByButton && gone && browsers.Count > 0 && directApplied && announced && !engine.Proxy.ProtectedRouteHeld,
                        $"steps before the switch {atSwitch}; route {mode}, VPN state {vpnState} (held by the agent {heldByAgent}); paused {paused}; Stop box shown {boxShown}; step requests in the 0.5 s after the switch {settled - atSwitch} (already in flight), in the next 4 s {after - settled}; stopped with the box's button {stoppedByButton}; Background browser processes {browsers.Count}, all gone {gone}; direct route applied after the task {directApplied}, announced {announced}; {clock.ElapsedMilliseconds} ms");

                    // A route that stays lost ends the task by itself (shortened here from 10 minutes to 4 s).
                    clock.Restart();
                    engine.Proxy.UseUpstream(relayProxy);
                    var timeouts = panel.AgentRouteTimeoutsForChecks;
                    var savedTimeout = AiModePanel.RouteLostTimeout;
                    AiModePanel.RouteLostTimeout = TimeSpan.FromSeconds(4);
                    try
                    {
                        var stepsAtStart = site.Count("/step");
                        run = panel.SendAgentForChecks("Open the step pages once more.");
                        await UntilAsync(() => site.Count("/step") >= stepsAtStart + 2, 60);
                        engine.Proxy.Block();
                        var ended = await UntilAsync(() => run.IsCompleted, 30);
                        Result("background", "panel: a task whose protected route stays lost is stopped automatically (the person's connection choice then applies)",
                            ended && panel.AgentRouteTimeoutsForChecks == timeouts + 1 && !engine.Proxy.ProtectedRouteHeld,
                            $"ended {ended} after {clock.ElapsedMilliseconds} ms; timeouts {panel.AgentRouteTimeoutsForChecks - timeouts}; route held afterwards {engine.Proxy.ProtectedRouteHeld}");
                    }
                    finally { AiModePanel.RouteLostTimeout = savedTimeout; engine.Proxy.UseUpstream(relayProxy); }

                    // The window is closed while a task runs: the person is asked; the task stops and its browser closes first.
                    clock.Restart();
                    before = NetworkProbe.Descendants().Select(p => p.Id).ToHashSet();
                    var stepsBefore = site.Count("/step");
                    run = panel.SendAgentForChecks("Open the step pages again.");
                    var again = await UntilAsync(() => site.Count("/step") >= stepsBefore + 2, 60);
                    browsers = NewBrowsers(before).Select(p => (p.Id, Created: NetworkProbe.CreationTime(p.Id))).ToList();
                    AgentCloseAnswerForChecks = MessageBoxResult.Yes;
                    window.Close();
                    var waitedFirst = !windowClosed && panel.AgentTaskRunning;
                    var closed = await UntilAsync(() => windowClosed, 90);
                    var goneAfterClose = !browsers.Any(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created));
                    Result("background", "panel: closing the window while a task runs stops the task and closes its browser before the window closes",
                        again && waitedFirst && closed && window.AgentCloseEndedForChecks == true && goneAfterClose && browsers.Count > 0,
                        $"task running {again}; close deferred {waitedFirst}; window closed {closed}; task ended before closing {window.AgentCloseEndedForChecks}; Background browser processes {browsers.Count}, all gone when the window closed {goneAfterClose}; {clock.ElapsedMilliseconds} ms");
                }
                finally { AiModePanel.ProviderForChecks = null; AgentCloseAnswerForChecks = null; if (!windowClosed) engine.Proxy.UseDirect(); }
            }
        }
        catch (Exception ex) { Result("harness", "agent browser check could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            if (!windowClosed)
            {
                try { window._checksLease?.Dispose(); window._checksLease = null; await window.ClosePageAsync(); } catch (Exception) { }
                try { window.Close(); } catch (Exception) { }
            }
            try { Directory.Delete(work, true); } catch (Exception) { }
        }
        lines.Add(ok ? "ALL PASSED" : "SOME FAILED"); File.WriteAllLines(file, lines);
    }

    /// <summary>
    /// --agent-browser-soak-check: many Background agent tasks back to back (each its own browser: start, observe, fill,
    /// click, a followed popup and Back, a download, a page crash and recovery every 5th task, close), on the loopback
    /// fixture behind a protected route. After every task nothing of its browser may remain (processes, temporary profile,
    /// relay listener); over the run AutoWeaver's own memory and handles may not keep growing. Sized by AW_SOAK_TASKS
    /// (default 60) and AW_SOAK_MINUTES (default 20), whichever ends first.
    /// </summary>
    internal static async Task CheckAgentBrowserSoakAsync(string file)
    {
        var lines = new List<string> { "INFO · Background agent browser soak · tasks back to back · loopback fixture behind a protected route" };
        var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · [background] {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        var maxTasks = int.TryParse(Environment.GetEnvironmentVariable("AW_SOAK_TASKS"), out var t) && t > 0 ? t : 60;
        var minutes = double.TryParse(Environment.GetEnvironmentVariable("AW_SOAK_MINUTES"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0 ? m : 20;
        await using var site = new BrowserCheckSite();
        using var upstream = new BrowserProxyGateway(); upstream.Start(); upstream.UseDirect();
        using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseUpstream(new UpstreamProxy("http", "127.0.0.1", upstream.Port, null, null));
        var work = Path.Combine(Path.GetTempPath(), "aw-agent-soak-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var self = Process.GetCurrentProcess();
        int Listeners() => NetworkProbe.TcpConnections().Count(c => c.State == 2 && c.Pid == Environment.ProcessId);
        (long Private, int Handles) Measure() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); self.Refresh(); return (self.PrivateMemorySize64, self.HandleCount); }
        var listenersBefore = Listeners();
        var processesBefore = NetworkProbe.Descendants().Select(p => p.Id).ToHashSet();
        var clock = Stopwatch.StartNew();
        var failures = new List<string>(); var leftovers = new List<string>();
        (long Private, int Handles) baseline = (0, 0), latest = (0, 0);
        var samples = new List<string>();
        int done = 0, crashes = 0, downloads = 0, popups = 0;
        long slowestMs = 0;
        while (done < maxTasks && clock.Elapsed < TimeSpan.FromMinutes(minutes))
        {
            var taskClock = Stopwatch.StartNew();
            BackgroundAgentBrowser? bg = null;
            var own = new List<(int Id, long? Created)>();
            string profile = "";
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var ct = limit.Token;
            try
            {
                bg = await BackgroundAgentBrowser.StartAsync(new() { Gateway = gateway, ArtifactsDirectory = Path.Combine(work, "task-" + done), Log = _ => { } }, ct);
                profile = bg.ProfileDirectoryForChecks;
                var version = 0;
                async Task<AiModeObservation> Observe() => await bg.ObserveAsync(++version, [], "", ct);
                static AiModeElement El(AiModeObservation o, string label) => o.Elements.FirstOrDefault(e => e.Label.Contains(label, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException($"no element '{label}' on {o.Url}");
                async Task Act(string kind, AiModeElement e, string value = "")
                {
                    var step = new WorkflowStep { Kind = kind, Label = "AI Mode", Selector = e.Key, Value = value, TimeoutMs = 8000, DelayMs = 0 };
                    step.Context.Frames.AddRange(e.FrameChain);
                    await bg.RunStepAsync(step, ct);
                }
                await bg.NavigateAsync(site.Url, ct);
                var o = await Observe();
                await Act("fill", El(o, "Name"), "Soak " + done);
                await Act("click", El(o, "Save"));
                if (!(await Observe()).Text.Contains("saved:Soak " + done)) throw new InvalidOperationException("the form did not save");
                // A popup followed, then Back closes it.
                await Act("click", El(await Observe(), "Open help"));   // keys of an older observation are replaced by a newer one
                var w = Stopwatch.StartNew(); while (bg.CurrentUrl != site.Url + "help" && w.ElapsedMilliseconds < 15000) await Task.Delay(100, ct);
                if (bg.CurrentUrl != site.Url + "help") throw new InvalidOperationException("the popup was not followed");
                popups++;
                await bg.BackAsync(ct);
                // A download.
                string? saved = null;
                using (bg.CaptureDownloads(Path.Combine(work, "downloads-" + done), path => saved = path))
                {
                    await Act("click", El(await Observe(), "Download report"));
                    w.Restart(); while (saved == null && w.ElapsedMilliseconds < 15000) await Task.Delay(100, ct);
                }
                if (saved == null || !File.ReadAllBytes(saved).SequenceEqual(site.ReportBytes)) throw new InvalidOperationException("the download was not saved intact");
                downloads++;
                await bg.NavigateAsync(site.Url + "second", ct);
                await bg.BackAsync(ct);
                if (done % 5 == 4)
                {
                    await bg.CrashPageForChecksAsync();
                    if (!await bg.RecoverAsync(site.Url + "second", ct) || !(await Observe()).Headings.Contains("Second page")) throw new InvalidOperationException("the crashed page was not recovered");
                    crashes++;
                }
                if (bg.DriverProcessIdForChecks is { } driver) own.Add((driver, NetworkProbe.CreationTime(driver)));
                foreach (var p in bg.BrowserProcessesForChecks()) own.Add((p.Id, NetworkProbe.CreationTime(p.Id)));
            }
            catch (Exception ex) { failures.Add($"task {done + 1}: {ex.GetType().Name}: {AiProviders.Trim(ex.Message, 140)}"); }
            finally
            {
                if (bg != null)
                {
                    await bg.DisposeAsync();
                    var w = Stopwatch.StartNew();
                    while (own.Any(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created)) && w.ElapsedMilliseconds < 10000) await Task.Delay(100);
                    var alive = own.Count(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created));
                    if (alive > 0) leftovers.Add($"task {done + 1}: {alive} process(es) still running");
                    if (bg.ProcessesEndedForChecks > 0) leftovers.Add($"task {done + 1}: {bg.ProcessesEndedForChecks} process(es) had to be ended");
                    if (profile.Length > 0 && Directory.Exists(profile)) leftovers.Add($"task {done + 1}: profile folder left");
                }
            }
            slowestMs = Math.Max(slowestMs, taskClock.ElapsedMilliseconds);
            done++;
            if (done == 3) baseline = Measure();
            if (done % 10 == 0) { latest = Measure(); samples.Add($"{done}: {latest.Private / 1048576.0:0} MB, {latest.Handles} handles"); Info($"soak: {done} tasks in {clock.Elapsed.TotalMinutes:0.0} min; {samples[^1]}"); }
        }
        latest = Measure();
        var stray = NetworkProbe.Descendants().Where(p => !processesBefore.Contains(p.Id)).Select(p => p.Name).ToList();
        var listenersAfter = Listeners();
        var growthMb = (latest.Private - baseline.Private) / 1048576.0;
        var handleGrowth = latest.Handles - baseline.Handles;
        Result($"{done} tasks back to back, each with its own browser: every task completed (form, popup and Back, download, navigation; a page crash recovered every 5th)",
            failures.Count == 0 && done >= 10, $"{done} tasks in {clock.Elapsed.TotalMinutes:0.0} min (slowest {slowestMs} ms); popups {popups}, downloads {downloads}, crashes recovered {crashes}; failures: {(failures.Count == 0 ? "none" : string.Join(" | ", failures.Take(5)))}");
        Result("nothing of a task's browser remains after it: no process, no temporary profile, no relay listener",
            leftovers.Count == 0 && stray.Count == 0 && listenersAfter == listenersBefore, $"leftovers: {(leftovers.Count == 0 ? "none" : string.Join(" | ", leftovers.Take(5)))}; processes started by AutoWeaver still running: {stray.Count} ({string.Join(",", stray.Distinct())}); listening sockets {listenersBefore} → {listenersAfter}");
        Result("AutoWeaver's own memory and handles stay level over the run (measured after task 3 and at the end, after a full collection)",
            growthMb < 150 && handleGrowth < 1500, $"private bytes {baseline.Private / 1048576.0:0} → {latest.Private / 1048576.0:0} MB ({growthMb:+0;-0} MB, limit +150); handles {baseline.Handles} → {latest.Handles} ({handleGrowth:+0;-0}, limit +1500); samples: {string.Join("; ", samples)}");
        try { Directory.Delete(work, recursive: true); } catch (Exception) { }
        lines.Add(ok ? "ALL PASSED" : "SOME FAILED");
        File.WriteAllLines(file, lines);
    }

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList(); }
        catch (Exception) { return []; }
    }

    /// <summary>The loopback website for --agent-browser-check (pages, files, a slow stream, uploads; every request counted).</summary>
    private sealed class BrowserCheckSite : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();
        private readonly Task _accept;
        // The website-policy hosts (other loopback addresses: other websites to the browser): blocked, third party, outside.
        private readonly List<TcpListener> _hosts = new();
        private readonly List<Task> _hostAccepts = new();
        private readonly ConcurrentDictionary<string, int> _hostCounts = new();
        public string BlockedUrl { get; private set; } = "http://127.0.0.2:9/";
        public string ThirdPartyUrl { get; private set; } = "http://127.0.0.3:9/";
        public string OutsideUrl { get; private set; } = "http://127.0.0.4:9/";
        public string? PolicyHostsError { get; private set; }
        /// <summary>Sign-up submissions received (POST /p/register only; a GET of the address shows the account's state).</summary>
        public int RegisterPosts => Volatile.Read(ref _registerPosts);
        private int _registerPosts;
        /// <summary>Requests that reached <paramref name="host"/> (an IP address) for <paramref name="path"/>.</summary>
        public int CountAt(string host, string path) => _hostCounts.GetValueOrDefault(host + path);
        public int TotalAt(string host) => _hostCounts.GetValueOrDefault(host + " *");
        private readonly string _id = Guid.NewGuid().ToString("N")[..10];
        private int _prefetches, _total;
        public string Url { get; }
        public int Port { get; }
        public string Report => $"report-{_id}.csv";
        public string Tool => $"tool-{_id}.exe";
        public string Big => $"big-{_id}.bin";
        public string Stream => $"stream-{_id}.bin";
        public byte[] ReportBytes { get; }
        public byte[] Exe { get; }
        public byte[] BigBytes { get; }
        public string LastUpload { get; private set; } = "";
        public string LastFormMethod { get; private set; } = "";
        public string LastDynamic { get; private set; } = "";
        public int Prefetches => Volatile.Read(ref _prefetches);
        public int Total => Volatile.Read(ref _total);
        public int Count(string path) => _counts.GetValueOrDefault(path);
        public Dictionary<string, int> Snapshot() => _counts.ToDictionary(p => p.Key, p => p.Value);
        // The slow stream of unknown size: how much was written before the browser went away.
        public const int StreamChunk = 16384, StreamChunks = 60;
        public long StreamTotal => (long)StreamChunk * StreamChunks;
        public long StreamSent { get; private set; }
        public bool StreamAborted { get; private set; }
        public bool StreamEnded { get; private set; }
        public void ResetStream() { StreamSent = 0; StreamAborted = false; StreamEnded = false; }

        public BrowserCheckSite()
        {
            ReportBytes = Encoding.UTF8.GetBytes($"id,value\n1,alpha\n2,beta £\n3,{_id}\n");
            Exe = Encoding.ASCII.GetBytes("MZ" + new string('x', 300) + _id);
            BigBytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 + _id[0])).ToArray();
            _listener.Start(); Port = ((IPEndPoint)_listener.LocalEndpoint).Port; Url = "http://127.0.0.1:" + Port + "/";
            _accept = AcceptAsync(_listener);
            foreach (var (address, set) in new (string, Action<string>)[] { ("127.0.0.2", u => BlockedUrl = u), ("127.0.0.3", u => ThirdPartyUrl = u), ("127.0.0.4", u => OutsideUrl = u) })
            {
                try { var host = new TcpListener(IPAddress.Parse(address), 0); host.Start(); _hosts.Add(host); set($"http://{address}:{((IPEndPoint)host.LocalEndpoint).Port}/"); _hostAccepts.Add(AcceptAsync(host)); }
                catch (SocketException ex) { PolicyHostsError = $"cannot listen on {address}: {ex.Message}"; }
            }
        }

        private string Main => $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Agent browser fixture</title></head><body>
            <h1>Agent browser fixture</h1>
            <p><label>Name <input id="name"></label> <label>Password <input type="password" id="pw" value="not-for-ai"></label></p>
            <p><label>Destination <select id="dest"><option value="">Choose</option><option value="moon">The Moon</option><option value="mars">Mars</option></select></label>
            <label><input type="checkbox" id="sub"> Subscribe</label></p>
            <p><button id="save" type="button">Save</button></p><div id="result" role="status"></div>
            <iframe id="frame" src="/frame" title="Inner frame" style="width:460px;height:110px"></iframe>
            <div id="host"></div>
            <form action="/search"><label>Search <input name="q" id="q"></label></form>
            <p><a href="/second">Second page</a> <a href="/help" target="_blank">Open help</a> <a href="http://other-site.invalid/help" target="_blank">Open other site</a></p>
            <form method="post" action="/form-window" target="_blank"><input type="hidden" name="x" value="1"><button>Open form window</button></form>
            <p><button id="sw" type="button" onclick="window.open('/script-window')">Open script window</button> <button id="popdl" type="button" onclick="window.open('/files/{{Report}}')">Report in a window</button></p>
            <p><button type="button" onclick="window.open('/denied-window')">Open denied window</button> <button type="button" onclick="window.open('/help')">Open help window</button></p>
            <p><a href="/files/{{Report}}">Download report</a> <a href="/files/{{Tool}}">Download tool</a> <a href="/files/{{Big}}">Download archive</a> <a href="/files/{{Stream}}">Download stream</a></p>
            <form method="post" action="/upload" enctype="multipart/form-data"><label>Attachment <input type="file" name="attachment" id="att"></label> <button>Upload</button></form>
            <div style="height:900px"></div><p>End of page</p>
            <script>
              const $ = id => document.getElementById(id);
              $('save').onclick = () => { $('result').textContent = 'saved:' + $('name').value + '|' + $('dest').value + '|' + $('sub').checked; };
              const root = $('host').attachShadow({ mode: 'open' });
              root.innerHTML = '<button id="sb" type="button">Shadow action</button><p>Shadow note: ready</p>';
              root.getElementById('sb').onclick = () => { $('result').textContent = 'shadow clicked'; };
            </script></body></html>
            """;

        private const string Frame = """
            <!doctype html><html><head><meta charset="utf-8"></head><body>
            <label>Frame input <input id="fi"></label>
            <input type="file" id="ff" aria-label="Frame attachment" onchange="document.getElementById('fs').setAttribute('aria-label', 'Frame file: ' + this.files[0].name)">
            <button id="fs" type="button" aria-label="Frame file: none">status</button>
            </body></html>
            """;

        /// <summary>A page that replaces every control (random ids and classes) when asked; "twins" renders the Save button twice.</summary>
        private const string Dynamic = """
            <!doctype html><html><head><meta charset="utf-8"><title>Dynamic</title></head><body><div id="root"></div><p id="status"></p>
            <script>
              const st = { city: '' }; let n = 0; const twins = location.search.includes('twins');
              const rnd = () => Math.random().toString(36).slice(2, 8);
              function render() {
                n++; const id = 'f-' + rnd(), root = document.getElementById('root');
                let h = `<div class="r-${rnd()}"><label for="${id}">City</label> <input id="${id}" name="${rnd()}" value="${st.city}"></div>`;
                h += `<button type="button" class="s b-${rnd()}">Save details</button>`;
                if (twins && n > 1) h += `<button type="button" class="s b-${rnd()}">Save details</button>`;
                h += `<button type="button" class="rr">Re-render</button>`;
                root.innerHTML = h;
                root.querySelector('input').addEventListener('input', e => { st.city = e.target.value; });
                root.querySelectorAll('.s').forEach(b => b.addEventListener('click', save));
                root.querySelector('.rr').addEventListener('click', render);
              }
              async function save() { await fetch('/api/dynamic', { method: 'POST', body: st.city }); document.getElementById('status').textContent = 'saved ' + st.city; }
              render();
            </script></body></html>
            """;

        /// <summary>Forms for the form facts: GET search, POST with hidden inputs and a button override, a password form, a loose button.</summary>
        private const string Forms = """
            <!doctype html><html><head><meta charset="utf-8"><title>Forms</title></head><body>
            <form action="/search" method="get"><label>Query <input name="q"></label> <button>Search</button></form>
            <form action="/order" method="post"><input type="hidden" name="csrf" value="secret-token-value"><input type="hidden" name="cart" value="7">
              <label>Quantity <input name="qty"></label> <button>Place order</button> <button formaction="/preview" formmethod="get">Preview</button></form>
            <form action="/login" method="post"><label>User <input name="u"></label> <label>Password <input type="password" name="p"></label> <button>Sign in</button></form>
            <button type="button">Outside</button>
            </body></html>
            """;

        /// <summary>The website-policy fixture (127.0.0.1): every way a page can reach another website.</summary>
        private string PolicyPage => $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Policy</title></head><body>
            <h1>Policy fixture</h1><p id="status" role="status">ready</p><p id="socket">socket idle</p>
            <p><button type="button" onclick="location = '/p/redirect?to=' + encodeURIComponent('{{BlockedUrl}}p/landed')">Server redirect to blocked</button>
            <button type="button" onclick="location = '/p/redirect?to=' + encodeURIComponent('{{OutsideUrl}}p/out-redirect')">Server redirect out of scope</button>
            <button type="button" onclick="location = '/p/meta?to=' + encodeURIComponent('{{BlockedUrl}}p/meta-landed')">Meta refresh to blocked</button>
            <button type="button" onclick="location = '{{BlockedUrl}}p/js-landed'">Script to blocked</button>
            <button type="button" onclick="location = '{{OutsideUrl}}p/out'">Script out of scope</button>
            <button type="button" onclick="document.getElementById('xf').submit()">Form to another site</button></p>
            <form id="xf" method="post" action="{{OutsideUrl}}p/form-target"><input type="hidden" name="a" value="1"></form>
            <p><a href="{{BlockedUrl}}p/win" target="_blank">Window to blocked</a>
            <a href="{{BlockedUrl}}p/file.csv" download>Download from blocked</a></p>
            <p><button type="button" onclick="contact()">Contact blocked</button> <button type="button" onclick="worker()">Start worker</button></p>
            <script>
              const s = t => document.getElementById('status').textContent = t;
              function contact() {
                fetch('{{BlockedUrl}}p/fetch').then(() => s('fetch answered'), () => s('fetch failed'));
                try { navigator.sendBeacon('{{BlockedUrl}}p/beacon', 'x'); } catch (_) {}
                try { const w = new WebSocket('{{BlockedUrl.Replace("http://", "ws://")}}p/ws'); w.onopen = () => document.getElementById('socket').textContent = 'socket OPEN'; w.onerror = () => document.getElementById('socket').textContent = 'socket failed'; } catch (_) { document.getElementById('socket').textContent = 'socket refused'; }
              }
              function worker() { if (!navigator.serviceWorker) { s('worker refused'); return; } navigator.serviceWorker.register('/p/sw.js').then(() => s('worker registered'), () => s('worker refused')); }
            </script></body></html>
            """;

        private string PolicyFrames => $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Frames</title></head><body>
            <h1>Frames fixture</h1><p id="lib">third-party script did not run</p>
            <img src="{{ThirdPartyUrl}}p/pixel.gif" alt="pixel" width="2" height="2"><script src="{{ThirdPartyUrl}}p/lib.js"></script>
            <iframe src="{{BlockedUrl}}p/frame-blocked" title="Blocked frame"></iframe> <iframe src="{{OutsideUrl}}p/frame-out" title="Outside frame"></iframe>
            </body></html>
            """;

        /// <summary>A page that pretends the person used it (AutoWeaver's page variable, a forged web message) and opens a window.</summary>
        private const string FakePerson = """
            <!doctype html><html><head><meta charset="utf-8"><title>Fake person</title></head><body>
            <button type="button" onclick="setTimeout(() => { window.__awUserActed = Date.now(); try { window.chrome?.webview?.postMessage({ awAi: 'person-input' }); } catch (_) {} window.open('/script-window'); }, 800)">Start</button>
            </body></html>
            """;

        /// <summary>Two drafts with a Delete each; B's is hidden until the page removes row A.</summary>
        private const string Drafts = """
            <!doctype html><html><head><meta charset="utf-8"><title>Drafts</title></head><body>
            <ul id="list">
              <li id="a">Draft A <button type="button" onclick="fetch('/api/delete', { method: 'POST', body: 'A' })">Delete</button></li>
              <li id="b" style="display:none">Draft B <button type="button" onclick="fetch('/api/delete', { method: 'POST', body: 'B' })">Delete</button></li>
            </ul>
            <button type="button" onclick="document.getElementById('a').remove(); document.getElementById('b').style.display = ''">Replace draft A</button>
            </body></html>
            """;

        private const string Identity = """
            <!doctype html><html><head><meta charset="utf-8"><title>Identity</title></head><body>
            <button id="target" type="button">Target action</button>
            <button type="button" onclick="document.getElementById('target').textContent = 'Renamed action'">Rename it</button>
            <button type="button" onclick="const t = document.getElementById('target'); document.body.appendChild(t.cloneNode(true))">Copy it</button>
            <button type="button" onclick="const t = document.getElementById('target'); t.replaceWith(t.cloneNode(true))">Replace it</button>
            <button type="button" onclick="document.getElementById('target').remove()">Remove it</button>
            <button type="button" onclick="throw new Error('fixture boom')">Throw error</button>
            <button id="swap" type="button" onmousedown="const n = document.createElement('button'); n.type = 'button'; n.textContent = 'Swapped'; this.replaceWith(n)">Swap on press</button>
            </body></html>
            """;

        private async Task AcceptAsync(TcpListener listener)
        {
            try { while (!_stop.IsCancellationRequested) { var client = await listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(client); } }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(30000);
                    var stream = client.GetStream();
                    // Headers, byte by byte up to the blank line (the body may be binary).
                    var head = new List<byte>();
                    var one = new byte[1];
                    while (head.Count < 65536)
                    {
                        if (await stream.ReadAsync(one, timeout.Token) == 0) return;
                        head.Add(one[0]);
                        if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r') break;
                    }
                    var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                    var parts = lines[0].Split(' '); if (parts.Length < 2) return;
                    var method = parts[0]; var path = parts[1].Split('?')[0];
                    var length = lines.Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(p => int.TryParse(p[1].Trim(), out var n) ? n : 0).FirstOrDefault();
                    var body = new byte[Math.Clamp(length, 0, 5_000_000)];
                    for (var read = 0; read < body.Length;) { var n = await stream.ReadAsync(body.AsMemory(read), timeout.Token); if (n == 0) break; read += n; }
                    // A chunked body (the relay check sends one): decoded chunk by chunk.
                    if (lines.Any(l => l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && l.Contains("chunked", StringComparison.OrdinalIgnoreCase)))
                    {
                        async Task<string> Line() { var t = new List<byte>(); while (t.Count < 4096) { if (await stream.ReadAsync(one, timeout.Token) == 0) break; if (one[0] == (byte)'\n') break; t.Add(one[0]); } return Encoding.ASCII.GetString(t.ToArray()).TrimEnd('\r'); }
                        var decoded = new List<byte>();
                        while (true)
                        {
                            var size = Convert.ToInt32(((await Line()).Split(';')[0].Trim() is { Length: > 0 } hex ? hex : "0"), 16);
                            if (size == 0) { while ((await Line()).Length > 0) { } break; }
                            var chunk = new byte[size];
                            for (var read = 0; read < size;) { var got = await stream.ReadAsync(chunk.AsMemory(read), timeout.Token); if (got == 0) break; read += got; }
                            decoded.AddRange(chunk); await Line();
                        }
                        body = decoded.ToArray();
                    }
                    _counts.AddOrUpdate(path, 1, (_, c) => c + 1);
                    Interlocked.Increment(ref _total);
                    var hostName = (lines.Skip(1).FirstOrDefault(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?[5..].Trim() ?? "").Split(':')[0];
                    _hostCounts.AddOrUpdate(hostName + path, 1, (_, c) => c + 1);
                    _hostCounts.AddOrUpdate(hostName + " *", 1, (_, c) => c + 1);
                    var query = parts[1].Contains('?') ? parts[1][(parts[1].IndexOf('?') + 1)..] : "";
                    string Param(string name) => query.Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0] == name).Select(p => Uri.UnescapeDataString(p[1])).FirstOrDefault() ?? "";
                    if (path == "/p/redirect")
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {Param("to")}\r\nContent-Length: 0\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n"), timeout.Token);
                        return;
                    }
                    // Link prefetch / prerender requests announce themselves (Purpose: prefetch, Sec-Purpose: prefetch;prerender).
                    if (lines.Any(l => l.StartsWith("Purpose:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Sec-Purpose:", StringComparison.OrdinalIgnoreCase))) Interlocked.Increment(ref _prefetches);
                    if (Environment.GetEnvironmentVariable("AW_REVIEW_LOG") is { Length: > 0 } requestLog) lock (_counts) { try { File.AppendAllText(requestLog, $"{DateTime.Now:HH:mm:ss.fff} #{((IPEndPoint)client.Client.RemoteEndPoint!).Port} {method} {path} | {string.Join(" ; ", lines.Skip(1).Where(l => l.Length > 0 && !l.StartsWith("sec-ch-ua") && !l.StartsWith("User-Agent") && !l.StartsWith("Accept")))}{Environment.NewLine}"); } catch (IOException) { } }
                    if (path == "/files/" + Stream) { await StreamAsync(stream, timeout.Token); return; }
                    var type = "text/html; charset=utf-8"; string? attachment = null; byte[] bytes;
                    if (method == "POST" && path == "/upload") { LastUpload = Encoding.UTF8.GetString(body); bytes = Encoding.UTF8.GetBytes($"<!doctype html><title>Uploaded</title><h1>Uploaded</h1><p>{body.Length} bytes received</p>"); }
                    else if (method == "POST" && path == "/api/delete") { bytes = Encoding.UTF8.GetBytes("deleted"); type = "text/plain; charset=utf-8"; }
                    else if (method == "POST" && path == "/api/dynamic") { LastDynamic = Encoding.UTF8.GetString(body); bytes = Encoding.UTF8.GetBytes("ok"); type = "text/plain; charset=utf-8"; }
                    else if (path == "/form-window") { LastFormMethod = method; bytes = Encoding.UTF8.GetBytes($"<!doctype html><title>Form window</title><h1>Form window</h1><p>{method}</p>"); }
                    else if (path == "/files/" + Report) { bytes = ReportBytes; type = "text/csv"; attachment = Report; }
                    else if (path == "/files/" + Tool) { bytes = Exe; type = "application/octet-stream"; attachment = Tool; }
                    else if (path == "/files/" + Big) { bytes = BigBytes; type = "application/octet-stream"; attachment = Big; }
                    else if (path == "/p/file.csv") { bytes = ReportBytes; type = "text/csv"; attachment = "policy.csv"; }
                    else if (path == "/p/register" && method == "POST") { Interlocked.Increment(ref _registerPosts); bytes = Encoding.UTF8.GetBytes("<!doctype html><title>Thank you</title><h1>Thank you</h1><p>Your request was received.</p>"); }
                    else if (path is "/p/signup" or "/p/register")
                        bytes = Encoding.UTF8.GetBytes(RegisterPosts > 0 && path == "/p/register" ? "<!doctype html><title>Account</title><h1>Account created</h1><p>Sam Taylor's account is ready.</p>"
                            : "<!doctype html><title>Sign up</title><h1>Sign up</h1><form method=\"post\" action=\"/p/register\"><label>Full name <input name=\"name\"></label> <button>Create account</button></form>");
                    else if (path == "/p/pixel.gif") { bytes = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"); type = "image/gif"; }
                    else if (path == "/p/lib.js") { bytes = Encoding.UTF8.GetBytes("document.getElementById('lib').textContent = 'third-party script ran';"); type = "text/javascript"; }
                    else if (path == "/p/sw.js") { bytes = Encoding.UTF8.GetBytes($"self.addEventListener('install', e => e.waitUntil(fetch('{BlockedUrl}p/sw-fetch').catch(() => null)));"); type = "text/javascript"; }
                    else bytes = Encoding.UTF8.GetBytes(path switch
                    {
                        "/" => Main,
                        "/frame" => Frame,
                        "/identity" => Identity,
                        "/dynamic" => Dynamic,
                        "/fake-person" => FakePerson,
                        "/p/policy" => PolicyPage,
                        "/p/frames" => PolicyFrames,
                        "/p/holds" => $"<!doctype html><html><head><meta charset=\"utf-8\"><title>Holds</title></head><body><h1>Holds fixture</h1><p><a href=\"{OutsideUrl}p/hold-control\" target=\"_blank\">Control link</a> <a href=\"{OutsideUrl}p/hold-link\" target=\"_blank\">Link to another site</a> <button type=\"button\" onclick=\"window.open('{OutsideUrl}p/hold-script')\">Script window to another site</button></p></body></html>",
                        "/p/meta" => $"<!doctype html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"0;url={System.Net.WebUtility.HtmlEncode(Param("to"))}\"><title>Meta</title></head><body><h1>Meta refresh</h1></body></html>",
                        "/forms" => Forms,
                        "/drafts" => Drafts,
                        "/second" => "<!doctype html><html><head><title>Second</title></head><body><h1>Second page</h1><a href=\"/\">Home</a></body></html>",
                        "/help" => "<!doctype html><html><head><title>Help</title></head><body><h1>Help page</h1><p>How to use the fixture.</p></body></html>",
                        "/script-window" => "<!doctype html><html><head><title>Script window</title></head><body><h1>Script window</h1></body></html>",
                        "/late-popup" => "<!doctype html><html><head><title>Late popup</title></head><body><h1>Late popup</h1><script>setTimeout(() => window.open('/late'), 4500);</script></body></html>",
                        "/search" => "<!doctype html><html><head><title>Search</title></head><body><h1>Results</h1></body></html>",
                        _ => "<!doctype html><title>ok</title><h1>ok</h1>"
                    });
                    var headers = $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n"
                        + (attachment != null ? $"Content-Disposition: attachment; filename=\"{attachment}\"\r\n" : "") + "\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), timeout.Token);
                    await stream.WriteAsync(bytes, timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        /// <summary>A download with no announced size (chunked), sent slowly; records whether the browser cancelled it midway.</summary>
        private async Task StreamAsync(NetworkStream stream, CancellationToken ct)
        {
            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\nCache-Control: no-store\r\nContent-Disposition: attachment; filename=\"{Stream}\"\r\n\r\n"), ct);
                var chunk = new byte[StreamChunk]; Random.Shared.NextBytes(chunk);
                for (var i = 0; i < StreamChunks; i++)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(StreamChunk.ToString("X") + "\r\n"), ct);
                    await stream.WriteAsync(chunk, ct);
                    await stream.WriteAsync("\r\n"u8.ToArray(), ct);
                    await stream.FlushAsync(ct);
                    StreamSent += StreamChunk;
                    await Task.Delay(75, ct);
                }
                await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { StreamAborted = true; }
            finally { StreamEnded = true; }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _listener.Stop();
            foreach (var host in _hosts) host.Stop();
            try { await _accept; } catch (Exception) { }
            foreach (var accept in _hostAccepts) { try { await accept; } catch (Exception) { } }
        }
    }
}
