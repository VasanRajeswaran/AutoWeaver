using System.Diagnostics;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class MainWindow
{
    /// <summary>
    /// Opens an isolated studio (temporary browser profile), waits until it is ready, closes it the normal way and
    /// writes the close time to <paramref name="file"/>. A caller times how long the process then takes to exit.
    /// </summary>
    internal static async Task CloseTimingAsync(string file)
    {
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        var timer = Stopwatch.StartNew();
        while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
        await Task.Delay(1500); // Let start-up background work begin, as it would for a person.
        System.IO.File.WriteAllText(file, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        window.Close();
    }

    /// <summary>
    /// Deleting a saved workflow, in an isolated studio with a temporary library: two workflows share a name (as people's
    /// copies often do); deleting the open one must remove exactly its file, drop it from the list, keep the other, and
    /// leave the editor empty rather than opening the look-alike. Writes "passed" or the failure to <paramref name="file"/>.
    /// </summary>
    internal static async Task CheckDeleteAsync(string file)
    {
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            Models.Workflow Make() => new() { Name = "Med_1", StartUrl = "https://practice.autoweaver.local/index.html", Steps = new() { new() { Kind = "click", Selector = "#gate", Label = "Click gate" } } };
            var doomed = Make(); var twin = Make();
            window._store.Save(doomed); window._store.Save(twin);
            window.RefreshLibrary(); window.SetWorkflow(window._library.First(flow => flow.Id == doomed.Id));
            window.DeleteCurrentWorkflow();
            var left = window._store.LoadAll();
            if (left.Any(flow => flow.Id == doomed.Id)) throw new InvalidOperationException("The deleted workflow's file is still in the library.");
            if (!left.Any(flow => flow.Id == twin.Id)) throw new InvalidOperationException("The other workflow with the same name was deleted too.");
            if (window._library.Any(flow => flow.Id == doomed.Id)) throw new InvalidOperationException("The deleted workflow is still in the workflow list.");
            if (window._workflow.Steps.Count != 0 || window._workflow.Id == twin.Id || window._workflow.Name.Length != 0) throw new InvalidOperationException("After deleting, the editor did not show the empty state.");
            await System.IO.File.WriteAllTextAsync(file, "passed");
        }
        catch (Exception ex) { await System.IO.File.WriteAllTextAsync(file, ex.ToString()); }
        finally { window.Close(); }
    }

    /// <summary>
    /// Start-up must open a real workflow, never leave an empty "Untitled workflow" on screen: the one that was open last
    /// time, else the most recently saved, even when the empty editor was touched before the library loaded (the
    /// browser's first page does that). Uses a temporary data folder and library. Writes "passed" or the failure.
    /// </summary>
    internal static async Task CheckStartupAsync(string file)
    {
        var data = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AutoWeaver-settings-check-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(data);
        Services.AppPaths.Override = data;
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            if (window._workflow.Name.Length != 0) throw new InvalidOperationException($"The empty editor shows the name '{window._workflow.Name}'.");
            Models.Workflow Make(string name) => new() { Name = name, StartUrl = "https://practice.autoweaver.local/index.html", Steps = new() { new() { Kind = "click", Selector = "#gate" } } };
            var opened = Make("Opened last time"); window._store.Save(opened); await Task.Delay(30);
            var newest = Make("Saved most recently"); window._store.Save(newest);
            void Start()
            {
                window._libraryLoaded = false;
                window.SetWorkflow(BlankWorkflow());
                window._workflow.StartUrl = "https://example.com/";   // the first page marks the empty editor as changed
                window.RefreshLibrary();
            }
            System.IO.File.WriteAllText(System.IO.Path.Combine(data, "last-workflow.txt"), opened.Id);
            Start();
            if (window._workflow.Id != opened.Id) throw new InvalidOperationException($"Start-up opened '{window._workflow.Name}' instead of the workflow open last time.");
            System.IO.File.WriteAllText(System.IO.Path.Combine(data, "last-workflow.txt"), Guid.NewGuid().ToString("N"));   // that one was deleted since
            Start();
            if (window._workflow.Id != newest.Id) throw new InvalidOperationException($"Start-up opened '{window._workflow.Name}' instead of the most recently saved workflow.");
            // Status-bar menus: with the VPN off, the IP menu offers Turn on VPN; the user-agent menu lists every profile and ticks the current one.
            var vpnMenu = new System.Windows.Controls.ContextMenu(); window.FillVpnMenu(vpnMenu);
            var vpnItems = vpnMenu.Items.OfType<System.Windows.Controls.MenuItem>().Select(item => (string)item.Header).ToList();
            if (window._engine.Vpn.State != Services.BrowserVpnState.Running && !vpnItems.Contains("Turn On VPN")) throw new InvalidOperationException("The IP menu does not offer Turn on VPN: " + string.Join(", ", vpnItems));
            var agentMenu = new System.Windows.Controls.ContextMenu(); window.FillUserAgentMenu(agentMenu);
            var agents = agentMenu.Items.OfType<System.Windows.Controls.MenuItem>().Where(item => item.IsEnabled && item.Header is string h && h != "User Agent Preferences…").ToList();
            if (agents.Count != window._browserSettings.Profiles.Count || agents.Count(item => item.IsChecked) != 1)
                throw new InvalidOperationException($"The user-agent menu lists {agents.Count} of {window._browserSettings.Profiles.Count} profiles with {agents.Count(item => item.IsChecked)} ticked.");
            await System.IO.File.WriteAllTextAsync(file, "passed");
        }
        catch (Exception ex) { await System.IO.File.WriteAllTextAsync(file, ex.ToString()); }
        finally { window.Close(); }
    }

    /// <summary>
    /// The manual (browsing) VPN end to end, with the saved servers, in an isolated studio: Turn on must clear the
    /// browser, connect within the per-server limit and verify a UK exit; Turn off must restore the normal connection.
    /// Writes "passed" (with the server and IP) or the failure, plus the studio log, to <paramref name="file"/>.
    /// </summary>
    internal static async Task CheckBrowsingVpnAsync(string file)
    {
        var log = new System.Text.StringBuilder();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            window._engine.Log += message => log.AppendLine(message);
            var connect = window.TurnOnBrowsingVpnAsync(rotate: false);
            timer.Restart();
            while (!connect.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(120)) await Task.Delay(100);
            if (!connect.IsCompleted) throw new InvalidOperationException("Turn on VPN was still trying after 2 minutes.");
            var vpn = window._engine.Vpn;
            if (vpn.State != Services.BrowserVpnState.Running || vpn.Verification is not { IsNordVerified: true } verified)
                throw new InvalidOperationException($"Turn on VPN ended in state {vpn.State} without a verified connection.");
            var summary = $"connected {vpn.ProfileName} · IP {verified.PublicIp} · {verified.Country} in {timer.Elapsed.TotalSeconds:0.0} s";
            window.TurnOffBrowsingVpn();
            await Task.Delay(500);
            if (vpn.State != Services.BrowserVpnState.Direct) throw new InvalidOperationException($"Turn off VPN left the browser in state {vpn.State}.");
            await System.IO.File.WriteAllTextAsync(file, "passed · " + summary + Environment.NewLine + log);
        }
        catch (Exception ex) { await System.IO.File.WriteAllTextAsync(file, ex + Environment.NewLine + "--- log ---" + Environment.NewLine + log); }
        finally { window.Close(); }
    }

    /// <summary>
    /// Real-VPN leak checks for the studio (WebView2) engine, without administrator rights: the browser's exit
    /// address, local DNS lookups (Windows DNS cache), every TCP connection of the WebView2 processes, WebRTC
    /// candidates, the kill switch when the tunnel dies, and reconnection. Read-only GETs to the IP-check service and
    /// a random nonexistent example.com name only.
    /// </summary>
    internal static async Task CheckNetworkLeaksStudioAsync(string file)
    {
        var report = new System.Text.StringBuilder();
        var allPassed = true;
        void Result(string name, bool ok, string detail) { allPassed &= ok; report.AppendLine($"{(ok ? "PASS" : "FAIL")} · studio (WebView2) · {name} · {detail}"); }
        var violations = new List<string>();
        using var stop = new CancellationTokenSource();
        var snapshots = NetworkProbe.LogProcessesAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "processes-studio.jsonl"), stop.Token);
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { var found = NetworkProbe.NonLoopbackTcp(NetworkProbe.Descendants()); lock (violations) violations.AddRange(found.Where(v => !violations.Contains(v))); } catch { }
                try { await Task.Delay(100, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            var engine = window._engine; var vpn = engine.Vpn;
            async Task<bool> TurnOnAsync(bool rotate)
            {
                var connect = window.TurnOnBrowsingVpnAsync(rotate);
                var wait = Stopwatch.StartNew();
                while (!connect.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(120)) await Task.Delay(100);
                return vpn.State == BrowserVpnState.Running && vpn.Verification is { IsNordVerified: true };
            }
            async Task<string> PageIpAsync()
            {
                try { await engine.NavigateAsync("https://api.ipify.org/"); } catch (Exception) { return ""; }
                return System.Text.Json.JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("document.body ? document.body.innerText.trim() : ''")) ?? "";
            }
            void NotTested(string name, string detail) => report.AppendLine($"NOT TESTED · studio (WebView2) · {name} · {detail}");
            var control = NetworkProbe.Uncached(NetworkProbe.DnsProbeNames);
            if (control != null) { try { await System.Net.Dns.GetHostAddressesAsync(control); } catch (Exception) { } }
            var controlSeen = control != null && NetworkProbe.DnsCacheContains(control);
            if (controlSeen) Result("DNS method control", true, $"a direct lookup of {control} appeared in the Windows DNS cache, so local lookups are visible");
            else NotTested("DNS method control", "a direct lookup does not appear in the Windows DNS cache here (needs administrator rights on this system)");

            if (!await TurnOnAsync(rotate: false)) throw new InvalidOperationException("The VPN did not connect and verify.");
            var verified = vpn.Verification!;
            var ip = await PageIpAsync();
            Result("browser exit address is the VPN", ip == verified.PublicIp, $"page saw {ip}, NordVPN verified {verified.PublicIp} ({vpn.ProfileName})");
            await Task.Delay(15000);   // idle with the browser open: background services get their chance to connect

            var directName = "aw-direct-" + Guid.NewGuid().ToString("N")[..12] + ".example.com";
            var tunnelName = "aw-tunnel-" + Guid.NewGuid().ToString("N")[..12] + ".example.com";
            try { await System.Net.Dns.GetHostAddressesAsync(directName); } catch (Exception) { }
            try { await engine.NavigateAsync("https://" + tunnelName + "/"); } catch (Exception) { }
            report.AppendLine($"  DNS probe names (studio): direct lookup {directName}; visited through the VPN {tunnelName}");
            var leak = controlSeen ? NetworkProbe.Uncached(NetworkProbe.DnsProbeNames.Where(n => n != control)) : null;
            if (leak == null) NotTested("no local DNS lookup for a visited site", "needs a working DNS observation method (see the control)");
            else
            {
                try { await engine.NavigateAsync("https://" + leak + "/"); } catch (Exception) { }
                await Task.Delay(1000);
                var leaked = NetworkProbe.DnsCacheContains(leak);
                Result("no local DNS lookup for a visited site", !leaked, leaked ? $"{leak} appeared in the Windows DNS cache: resolved locally" : $"{leak} was visited but never reached the Windows DNS client");
            }

            // WebRTC on a real page through the tunnel: candidates must carry no IP address.
            await PageIpAsync();
            await engine.ExecuteScriptAsync("window.__rtc=null;(async()=>{const f=[];try{const pc=new RTCPeerConnection({iceServers:[{urls:'stun:stun.l.google.com:19302'}]});pc.createDataChannel('p');pc.onicecandidate=e=>{if(e.candidate&&e.candidate.candidate)f.push(e.candidate.candidate)};await pc.setLocalDescription(await pc.createOffer());await new Promise(r=>setTimeout(r,3000));pc.close();}catch(e){f.push('error '+e.name)}window.__rtc=f;})()");
            string[] candidates = [];
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(100);
                var raw = await engine.ExecuteScriptAsync("window.__rtc ? JSON.stringify(window.__rtc) : null");
                if (raw != "null") { candidates = System.Text.Json.JsonSerializer.Deserialize<string[]>(System.Text.Json.JsonSerializer.Deserialize<string>(raw)!) ?? []; break; }
            }
            // Field 5 of an ICE candidate is its address: anything other than an obfuscated "<uuid>.local" name exposes the computer.
            var addressed = candidates.Where(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries) is var parts && (parts.Length < 5 || !parts[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase))).ToArray();
            Result("WebRTC exposes no IP address", addressed.Length == 0, $"{candidates.Length} candidate(s), {addressed.Length} with an IP address" + (addressed.Length > 0 ? ": " + string.Join(" | ", addressed) : ""));

            // Kill switch: the tunnel dies; the browser must be blocked, not switched to the normal connection.
            var helper = NetworkProbe.Descendants().FirstOrDefault(p => p.Name.Equals("wireproxy.exe", StringComparison.OrdinalIgnoreCase));
            if (helper != null) using (var process = Process.GetProcessById(helper.Id)) process.Kill();
            var blocked = Stopwatch.StartNew();
            while (!(vpn.State == BrowserVpnState.Blocked && engine.Proxy.Mode == BrowserProxyMode.Blocked) && blocked.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
            var afterKill = await PageIpAsync();
            Result("tunnel loss blocks the browser (no normal-connection fallback)", helper != null && vpn.State == BrowserVpnState.Blocked && engine.Proxy.Mode == BrowserProxyMode.Blocked && afterKill.Length == 0,
                $"helper killed: {helper != null}; state {vpn.State}, gateway {engine.Proxy.Mode} after {blocked.ElapsedMilliseconds} ms; IP page afterwards: {(afterKill.Length == 0 ? "did not load" : afterKill)}");

            // Reconnect with another server: verified again before the browser uses it.
            var reconnected = await TurnOnAsync(rotate: true);
            var again = reconnected ? await PageIpAsync() : "";
            Result("reconnect verifies the new exit before use", reconnected && again == vpn.Verification?.PublicIp, $"{vpn.ProfileName}: page saw {again}, verified {vpn.Verification?.PublicIp}");
            window.TurnOffBrowsingVpn();
        }
        catch (Exception ex) { allPassed = false; report.AppendLine("FAIL · studio (WebView2) · check could not complete · " + ex.Message); }
        finally
        {
            stop.Cancel(); await sampler; await snapshots;
            lock (violations) Result("WebView2 processes never connect anywhere but the local gateway", violations.Count == 0,
                violations.Count == 0 ? "every TCP connection sampled (every 100 ms) went to 127.0.0.1" : string.Join("; ", violations));
            window.Close();
        }
        await System.IO.File.WriteAllTextAsync(file, (allPassed ? "passed" : "FAILED") + Environment.NewLine + report);
    }

    /// <summary>For the UI screenshot check: opens the Run log tab with the given lines, coloured as in normal use.</summary>
    /// <summary>For the layout captures: a sample workflow with two step groups (never saved).</summary>
    internal void PreviewGroups()
    {
        WorkflowStep Step(string name, string kind = "click") => new() { Kind = kind, Label = name, Selector = "#" + name, Url = "https://example.test/" };
        var flow = new Workflow { Name = "Groups preview", StartUrl = "https://example.test/", Steps = new(new[] { Step("Open site", "navigate"), Step("Email", "fill"), Step("Password", "fill"), Step("Sign in"), Step("Search", "fill"), Step("Open result"), Step("Wait for results", "waitFor"), Step("Scroll list", "scroll"), Step("Check total", "assertText"), Step("Summarise page", "aiAgent"), Step("Send to API", "apiRequest"), Step("Pause 2 s", "wait"), Step("Capture", "screenshot") }) };
        var login = new StepGroup { Name = "Login", Color = StepGrouping.NextColor(flow) }; flow.Groups.Add(login);
        StepGrouping.Assign(flow, [flow.Steps[1], flow.Steps[2], flow.Steps[3]], login.Id);
        var search = new StepGroup { Name = "Search", Color = StepGrouping.NextColor(flow) }; flow.Groups.Add(search);
        StepGrouping.Assign(flow, [flow.Steps[4], flow.Steps[5]], search.Id);
        var nest = new StepNest { Name = "Pick a check", Mode = StepNests.RandomMode, Collapsed = false }; flow.Nests.Add(nest);   // an expanded randomized nest, for the preview
        flow.Steps[7].NestId = nest.Id; flow.Steps[8].NestId = nest.Id;
        var checks = new StepGroup { Name = "Checks", Color = "#A78BFA" }; flow.Groups.Add(checks);
        StepGrouping.Assign(flow, [flow.Steps[7], flow.Steps[8]], checks.Id);
        flow.Steps[2].ApiEndpoint = "https://api.example.test/password";   // an API value, for its badge
        SetWorkflow(flow);
        flow.Steps[1].Status = "Passed"; flow.Steps[2].Status = "Running";
        StepsList.SelectedIndex = 1;   // first grouped step selection must not select the header
    }

    internal void PreviewLog(params string[] lines)
    {
        SideTabs.SelectedItem = LogTab;
        foreach (var line in lines) Log(line);
        FlushLog();
    }

    internal static async Task CheckShutdownAsync()
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolated check only.");
        // Keep the lookup separate from the process we own. Closing the helper
        // here reproduces the race between GetProcessById and SafeHandle.
        using (var helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--owned-helper-check")
               { UseShellExecute = false, CreateNoWindow = true })!)
        {
            using var lookup = Process.GetProcessById(helper.Id);
            using var other = Process.GetProcessById(helper.Id);
            var started = new DateTimeOffset(helper.StartTime);
            var reused = BackgroundWorkerClient.MatchesWorker(other, started.AddSeconds(-1));
            helper.Kill();
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (reused || BackgroundWorkerClient.MatchesWorker(lookup, started))
                throw new InvalidOperationException("A stale or exited process matched the worker.");
        }
        var queue = new BackgroundJobStore(System.IO.Path.Combine(TestIsolation.Root!, "exit-race"));
        var client = new BackgroundWorkerClient(queue.RootDirectory);
        Task stop;
        using (queue.TryAcquireWorkerLease() ?? throw new InvalidOperationException("Worker test lease unavailable."))
        {
            stop = client.StopWorkerAndWaitAsync();
            await Task.Delay(200);
            if (stop.IsCompleted) throw new InvalidOperationException("Shutdown ignored a worker still holding its lease.");
        }
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await client.StopWorkerAndWaitAsync();
        if (!client.GetStatus().StopRequested) throw new InvalidOperationException("Repeated stop lost the persisted stop request.");
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready || !window._engine.CurrentUrl.StartsWith("https://practice.autoweaver.local/"))
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new InvalidOperationException("Shutdown test browser did not initialize.");
                await Task.Delay(30);
            }
            // Isolated profile + blocked gateway: no user profile, VPN or external IP service.
            window._engine.Proxy.Block();
            window._runAutoIdentity = window._automaticConnectionTouched = true;
            window._ready = false; // Keep this local cleanup check away from external IP services.
            await window.EndRunConnectionAsync(false);
            if (window._engine.Proxy.Mode != Services.BrowserProxyMode.Direct)
                throw new InvalidOperationException("Cancelled-run cleanup did not restore the normal route.");
            window._ready = true;
            window._engine.Proxy.Block();
            window.StartPublicIpMonitor();
            window._engine.Vpn.Disconnect(blockTraffic: true); // Queue a route-change UI callback.
            window.Close();
            await window.RefreshPublicIpAsync(); // Already-disposed refresh must be a no-op.
            await window.EndRunConnectionAsync(false); // Cancelled-run cleanup after close too.
            timer.Restart();
            while (window._ipChecking)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("The closing window left its IP verification running.");
                await Task.Delay(30);
            }
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!window._closing || window._ipTimer.IsEnabled || window._ipStateChanged != null)
                throw new InvalidOperationException("Shutdown left the IP timer or VPN listener attached.");
            if (!window._windowLifetime.IsCancellationRequested || window._controlTimer.IsEnabled)
                throw new InvalidOperationException("Shutdown did not cancel scheduler polling and stop its timer.");
        }
        finally { if (!window._closing) window.Close(); }
    }

    internal static async Task CheckClosePolicyAsync(bool keep)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolated check only.");
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            var limit = DateTime.UtcNow.AddSeconds(20);
            while (!window._ready && DateTime.UtcNow < limit) await Task.Delay(50);
            if (!window._ready) throw new Exception("Studio did not become ready.");
            var browser = window._studioBrowserProcess;
            var browserId = browser?.Id;
            var path = System.IO.Path.Combine(TestIsolation.Root!, "close-draft.awflow");
            var flow = new Models.Workflow { Steps = new() { new() { Kind = "wait", DelayMs = 1000, Label = "Saved" } } };
            window._store.SaveAs(flow, path); var catalog = WorkflowDatabase.InitializeRecipes(path);
            window.SetWorkflow(WorkflowDatabase.OpenRecipeEditor(path, catalog.OriginalRecipe));
            var pending = window.StepDelayBox;
            window._browserSettings.KeepServerWorkerRunningAfterStudioCloses = keep;
            window._unattendedWorker.StartWorker();
            limit = DateTime.UtcNow.AddSeconds(20);
            while (!window._unattendedWorker.GetStatus().IsRunning && DateTime.UtcNow < limit) await Task.Delay(50);
            if (!window._unattendedWorker.GetStatus().IsRunning) throw new Exception("Worker did not start.");
            pending.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)!.UpdateTarget();
            pending.Text = "2156";
            using var helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--owned-helper-check") { UseShellExecute = false, CreateNoWindow = true })!;
            EngineMaintenance.TrackOwnedHelper(Process.GetProcessById(helper.Id));
            window._exerciseClosePathForChecks = true;
            window.Close(); window.Close(); // Repeated close during async cleanup is harmless.
            limit = DateTime.UtcNow.AddSeconds(40);
            while (!closed && DateTime.UtcNow < limit) await Task.Delay(50);
            if (!closed) throw new Exception("Close policy left the window open.");
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            if (WorkflowDatabase.OpenRecipeEditor(path, catalog.OriginalRecipe).Steps[0].DelayMs != 2156) throw new Exception($"Close lost the uncommitted delay: input={pending.Text}, model={window._workflow.Steps[0].DelayMs}, dirty={window._dirty}, accepted={window._shutdownAccepted}.");
            if (window._unattendedWorker.GetStatus().IsRunning != keep) throw new Exception("Worker keep/stop setting not respected.");
            if (browserId is { } id)
            {
                try { using var process = Process.GetProcessById(id); if (!process.HasExited) throw new Exception("Studio browser left running."); }
                catch (ArgumentException) { }
            }
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, keep ? "close-keep-check.txt" : "close-stop-check.txt"), "PASS close commits pending recipe edits; repeated close is safe; owned browser exited; worker policy respected.");
        }
        finally { await window._unattendedWorker.StopWorkerAndWaitAsync(); if (!closed) { window._exerciseClosePathForChecks = false; window.Close(); } }
    }

    internal static async Task CheckMhtmlSaveAsync()
    {
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!window._ready && DateTime.UtcNow < deadline) await Task.Delay(50);
            if (!window._ready) throw new Exception("Test browser did not start.");
            var core = window.Browser.LiveCore();
            var fixture = System.IO.Path.Combine(TestIsolation.Root!, "archive-fixture.html");
            await System.IO.File.WriteAllTextAsync(fixture, "<html><head><title>Local archive fixture</title><style>body{color:navy}</style></head><body><h1>ARCHIVE_FIXTURE_2156</h1><input id='field' value='local fixture'><button>Local button</button></body></html>");
            await window._engine.NavigateAsync(LocalPage.FromPath(fixture));
            if (!(await core.ExecuteScriptAsync("document.title")).Contains("Local archive fixture")) throw new Exception("Local archive fixture was not loaded.");
            var url = core.Source;
            var path = System.IO.Path.Combine(TestIsolation.Root!, "saved-page.mhtml");
            await MhtmlPageArchive.SaveAsync(core, path);
            var content = await System.IO.File.ReadAllTextAsync(path);
            if (!content.Contains("multipart/related") || !content.Contains("ARCHIVE_FIXTURE_2156")) throw new Exception("Archive omitted the local page.");
            if (core.Source != url) throw new Exception("Saving navigated away from the page.");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await MhtmlPageArchive.SaveAsync(core, path, cancelled.Token); throw new Exception("Cancelled save was accepted."); }
            catch (OperationCanceledException) { }
            if (await System.IO.File.ReadAllTextAsync(path) != content) throw new Exception("Cancelled save replaced the existing file.");
            if (System.IO.Directory.GetFiles(TestIsolation.Root!, ".autoweaver-page-*.tmp").Length != 0) throw new Exception("Temporary file left behind.");
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "mhtml-save-check.txt"), "PASS archive contains local DOM and MIME resources; save does not navigate; cancelled save preserves existing file; no temporary files remain.");
        }
        finally { await window.CloseStudioResourcesAsync(); window.Close(); }
    }
}
