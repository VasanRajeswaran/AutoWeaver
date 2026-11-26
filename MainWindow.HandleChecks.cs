using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AutoWeaver;

/// <summary>
/// --browser-handles-check: where the handles that remain after Studio browser restarts come from. Four arms of the same
/// number of cycles, each measured as a census of this process's handles by kernel type (after a full collection, for
/// measurement only), with the ETW providers this process registered (one EtwRegistration handle each, named where the
/// provider is known) and the names behind File and Key handles, and again after idle periods:
///   1. environment only (CoreWebView2Environment.CreateAsync, no browser started);
///   2. pure WebView2 (a control is started and disposed; no AutoWeaver code in the loop);
///   3. AutoWeaver's full path (lifecycle lease, page, Close page), twice: a second batch after the idle periods shows
///      whether what remained grows with use (a leak) or was a one-time allocation (it does not grow again);
///   4. one environment reused for every browser (if the runtime allows it).
/// If arms 2 and 3 grow alike, the growth is the runtime's, not AutoWeaver's.
/// </summary>
public partial class MainWindow
{
    private sealed record HandleSnapshot(int Total, Dictionary<string, int> Types, Dictionary<Guid, int> Etw, Dictionary<string, int> Named);

    internal static async Task CheckBrowserHandlesAsync(string file, int cycles)
    {
        var lines = new List<string> { $"INFO · {cycles} cycles per arm; handle counts of this process by kernel type, its ETW provider registrations and its File/Key handle names, read after a full collection (measurement only); idle re-reads after 120 s and 600 s." };
        void Line(string s) { lines.Add(s); File.WriteAllLines(file, lines); }
        using var self = Process.GetCurrentProcess();
        static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        var providerName = HandleCensus.ProviderNames();
        string[] traced = ["amsi.dll", "MpOav.dll", "wbemprox.dll", "fastprox.dll", "wbemcomn.dll", "userenv.dll"];
        var loadedAtStart = self.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).Where(n => traced.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        var tracing = DllLoadTrace.Start(traced);
        HandleSnapshot Census() { Collect(); self.Refresh(); return new(self.HandleCount, HandleCensus.ByType(), HandleCensus.EtwProviders(), HandleCensus.Named()); }
        string Delta(HandleSnapshot a, HandleSnapshot b, int perCycles) =>
            $"{b.Total - a.Total:+0;-0;0} total ({(b.Total - a.Total) / (double)perCycles:+0.000;-0.000;0} per cycle) · {Or(HandleCensus.Difference(a.Types, b.Types))}";
        static string Or(string s) => s.Length == 0 ? "no change" : s;
        void Detail(string arm, HandleSnapshot a, HandleSnapshot b)
        {
            Line($"METRIC · {arm} · ETW providers registered by this process (registrations) · {Or(HandleCensus.Difference(a.Etw, b.Etw, providerName))}");
            Line($"METRIC · {arm} · File/Key handles by name · {Or(HandleCensus.Difference(a.Named, b.Named))}");
        }
        var runtime = EngineBootstrap.WebView2Folder;
        var root = Path.Combine(AppPaths.DataRoot, "handle-arms"); Directory.CreateDirectory(root);
        var host = new Window { Width = 800, Height = 600, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var holder = new System.Windows.Controls.Border(); host.Content = holder; host.Show();
        var initial = Census();
        Line($"INFO · at start: {initial.Total} handles; {initial.Etw.Values.Sum()} ETW registrations of {initial.Etw.Count} providers ({string.Join(", ", initial.Types.OrderByDescending(t => t.Value).Take(8).Select(t => $"{t.Key} {t.Value}"))})");
        async Task Idle(string arm, HandleSnapshot start, int seconds, int perCycles)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            var now = Census();
            Line($"METRIC · {arm} · after {seconds} s idle · {Delta(start, now, perCycles)}");
            Detail($"{arm} · after {seconds} s idle", start, now);
        }

        // Arm 1: environment objects only.
        {
            var warm = await CoreWebView2Environment.CreateAsync(runtime, Path.Combine(root, "env-only"));
            warm = null; Collect();
            var start = Census();
            for (var i = 0; i < cycles; i++) { var environment = await CoreWebView2Environment.CreateAsync(runtime, Path.Combine(root, "env-only")); GC.KeepAlive(environment); }
            var end = Census();
            Line($"METRIC · 1. environment only (no browser) · {Delta(start, end, cycles)}");
            Detail("1. environment only", start, end);
        }

        // Arm 2: pure WebView2 (create, start, dispose, wait for the browser to exit).
        async Task<bool> PureCycle(CoreWebView2Environment? reuse, string profile)
        {
            var environment = reuse ?? await CoreWebView2Environment.CreateAsync(runtime, profile, new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess = true });
            var control = new WebView2(); holder.Child = control;
            await control.EnsureCoreWebView2Async(environment);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CoreWebView2BrowserProcessExitedEventArgs> onExit = (_, _) => exited.TrySetResult();
            environment.BrowserProcessExited += onExit;
            holder.Child = null; control.Dispose();
            var ok = await Task.WhenAny(exited.Task, Task.Delay(15000)) == exited.Task;
            environment.BrowserProcessExited -= onExit;
            return ok;
        }
        {
            await PureCycle(null, Path.Combine(root, "pure"));   // warm-up (first-use loads)
            var start = Census(); var timeouts = 0;
            for (var i = 0; i < cycles; i++) if (!await PureCycle(null, Path.Combine(root, "pure"))) timeouts++;
            var end = Census();
            Line($"METRIC · 2. pure WebView2, new environment each time (no AutoWeaver code) · {Delta(start, end, cycles)} · browser exit timeouts {timeouts}");
            Detail("2. pure WebView2", start, end);
            await Idle("2. pure WebView2", start, 120, cycles);
        }

        // Arm 4: one environment reused for every browser (does the runtime allow a new browser after the last exited?).
        {
            string outcome;
            try
            {
                var shared = await CoreWebView2Environment.CreateAsync(runtime, Path.Combine(root, "reuse"), new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess = true });
                await PureCycle(shared, ""); await PureCycle(shared, "");   // warm-up and the first reuse after an exit
                var start = Census(); var timeouts = 0;
                for (var i = 0; i < cycles; i++) if (!await PureCycle(shared, "")) timeouts++;
                var end = Census();
                outcome = $"{Delta(start, end, cycles)} · browser exit timeouts {timeouts}";
                Detail("4. one environment reused", start, end);
            }
            catch (Exception ex) { outcome = "not supported by this runtime: " + ex.GetType().Name + ": " + ex.Message; }
            Line($"METRIC · 4. one environment reused for every browser · {outcome}");
        }
        host.Close();

        // Arm 3: AutoWeaver's full path, two batches separated by idle periods.
        await using var site = new MonitoringChecks.TestSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var wait = Stopwatch.StartNew(); while (!window._ready && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
            window._engine.Proxy.UseDirect();
            async Task Cycle() { window.AddressBox.Text = site.Url + "searchform"; await window.NavigateFromAddress(); await window.ClosePageAsync(); var t = Stopwatch.StartNew(); while (Studio().Processes > 0 && t.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50); }
            await Cycle(); await Cycle();
            var start = Census();
            for (var i = 0; i < cycles; i++) await Cycle();
            var end = Census();
            Line($"METRIC · 3a. AutoWeaver full path (lease, page, Close page), batch 1 · {Delta(start, end, cycles)} · starts {window.StudioLifecycle.Starts}, stops {window.StudioLifecycle.Stops}");
            Detail("3a. AutoWeaver batch 1", start, end);
            await Idle("3a. AutoWeaver batch 1", start, 120, cycles);
            await Idle("3a. AutoWeaver batch 1", start, 480, cycles);   // 600 s in all
            var second = Census();
            for (var i = 0; i < cycles; i++) await Cycle();
            var secondEnd = Census();
            Line($"METRIC · 3b. AutoWeaver full path, batch 2 (after the idle periods) · {Delta(second, secondEnd, cycles)} · vs the start of batch 1 {Delta(start, secondEnd, cycles * 2)}");
            Detail("3b. AutoWeaver batch 2", second, secondEnd);
            await Idle("3b. AutoWeaver batch 2 (vs the start of batch 1)", start, 120, cycles * 2);
            Line($"INFO · AutoWeaver starts {window.StudioLifecycle.Starts}, stops {window.StudioLifecycle.Stops}, Studio processes now {Studio().Processes}");
        }
        finally { window.Close(); }
        DllLoadTrace.Stop();
        Line($"INFO · DLL load trace for the DLLs that register the providers seen above ({string.Join(", ", traced)}): tracing {(tracing ? "on" : "unavailable")}; already loaded at start: {(loadedAtStart.Count == 0 ? "none" : string.Join(", ", loadedAtStart))}");
        foreach (var load in DllLoadTrace.Report()) Line("TRACE · " + load);
        Line("DONE");
    }
}
