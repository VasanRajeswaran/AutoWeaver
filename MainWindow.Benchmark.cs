using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --ui-benchmark: repeatable UI measurements for the design and performance work. Startup (process start → first
/// render → Studio ready), opening times of the major windows (median of 5, first open reported separately), the AI Mode
/// panel, memory, handles and idle CPU. Runs in an isolated test data folder; nothing is sent anywhere.
/// </summary>
public partial class MainWindow
{
    internal static async Task RunUiBenchmarkAsync(string file)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Benchmark isolation required.");
        var lines = new List<string>();
        void Line(string s) { lines.Add(s); File.WriteAllLines(file, lines); }
        var process = Process.GetCurrentProcess();
        var started = process.StartTime;
        double SinceStart() => (DateTime.Now - started).TotalMilliseconds;
        Line($"INFO · this PC · {Environment.ProcessorCount} logical processors · {Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0)} GB RAM · Windows {Environment.OSVersion.Version} · .NET {Environment.Version} · render tier {System.Windows.Media.RenderCapability.Tier >> 16}");

        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 900, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var rendered = new TaskCompletionSource<double>();
        window.ContentRendered += (_, _) => rendered.TrySetResult(SinceStart());
        window.Show();
        var firstRender = await rendered.Task;
        var clock = Stopwatch.StartNew();
        while (!window._ready && clock.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(10);
        var ready = SinceStart();
        Line($"METRIC · startup · process start → main window rendered · {firstRender:0} ms");
        Line($"METRIC · startup · process start → Studio browser ready · {ready:0} ms");

        async Task<double> Open(Func<Window> create)
        {
            var w = create();
            w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.Top = -20000;
            var done = new TaskCompletionSource<bool>();
            w.ContentRendered += (_, _) => done.TrySetResult(true);
            var t = Stopwatch.StartNew();
            w.Show();
            await done.Task;
            await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var ms = t.Elapsed.TotalMilliseconds;
            w.Close();
            return ms;
        }
        var windows = new (string Name, Func<Window> Create)[]
        {
            ("Agents (AI Completion Agents)", () => new AiCompletionAgentsWindow(() => (null, "not connected"), "Agents")),
            ("Browser & engine updates", () => new EngineUpdatesWindow()),
            ("Network & Connections", () => new NetworkConnectionsWindow(null, "Direct")),
            ("Records", () => new RecordsWindow([])),
            ("Network kill switch", () => new KillSwitchWindow()),
            ("Server Worker", () => new ServerWorkerWindow()),
            ("Jobs server", () => new JobsServerWindow()),
        };
        foreach (var (name, create) in windows)
        {
            var times = new List<double>();
            for (var i = 0; i < 6; i++) times.Add(await Open(create));
            var warm = times.Skip(1).OrderBy(x => x).ToList();
            Line($"METRIC · open window · {name} · first {times[0]:0} ms · warm median {warm[warm.Count / 2]:0} ms (5 runs, {warm.First():0}–{warm.Last():0})");
        }
        var panelTimes = new List<double>();
        for (var i = 0; i < 6; i++)
        {
            var t = Stopwatch.StartNew();
            window.AiMode_Click(window, new RoutedEventArgs());
            window.UpdateLayout();
            await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            panelTimes.Add(t.Elapsed.TotalMilliseconds);
            window.AiMode_Click(window, new RoutedEventArgs());
            await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        var panelWarm = panelTimes.Skip(1).OrderBy(x => x).ToList();
        Line($"METRIC · AI Mode panel open · first {panelTimes[0]:0} ms · warm median {panelWarm[panelWarm.Count / 2]:0} ms");

        process.Refresh();
        Line($"METRIC · memory after the windows · working set {process.WorkingSet64 / 1048576} MB · private {process.PrivateMemorySize64 / 1048576} MB · managed heap {GC.GetTotalMemory(false) / 1048576} MB · handles {process.HandleCount} · threads {process.Threads.Count}");
        var cpuBefore = process.TotalProcessorTime; var wall = Stopwatch.StartNew();
        await Task.Delay(10000);
        process.Refresh();
        var idle = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds / wall.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
        Line($"METRIC · idle CPU over 10 s (Studio open, no run) · {idle:0.00}% of all cores");
        var browsers = Process.GetProcessesByName("msedgewebview2").Length;
        Line($"INFO · WebView2 processes running · {browsers}");
        window.Close();
        Line("DONE");
    }
}
