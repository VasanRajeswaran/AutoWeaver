using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --profile-check: deep profiling with large fixtures in an isolated test data folder. Every scenario reports wall time,
/// UI-thread responsiveness (the longest stall and the 95th percentile of a 10 ms heartbeat while it runs) and, where it
/// matters, memory, handle and GDI/USER object trends. Retained memory is read after a full collection for measurement
/// only; the app itself never forces collections. Nothing is sent anywhere.
/// </summary>
public partial class MainWindow
{
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flags);

    /// <summary>A 10 ms heartbeat on the UI thread: a late tick is time the UI could not respond.</summary>
    private sealed class UiStallProbe
    {
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = new();
        private readonly List<double> _gaps = new();
        private double _last;
        public UiStallProbe(Dispatcher dispatcher)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Input, dispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
            _timer.Tick += (_, _) => { var now = _clock.Elapsed.TotalMilliseconds; _gaps.Add(now - _last); _last = now; };
        }
        public void Start() { _gaps.Clear(); _clock.Restart(); _last = 0; _timer.Start(); }
        public string Stop()
        {
            _timer.Stop();
            if (_gaps.Count == 0) return "UI stall n/a";
            var sorted = _gaps.OrderBy(g => g).ToList();
            var p95 = sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(sorted.Count * 0.95) - 1)];
            return $"longest UI stall {sorted[^1]:0} ms, p95 heartbeat {p95:0} ms, stalls >100 ms: {sorted.Count(g => g > 100)}";
        }
    }

    internal static async Task RunProfileAsync(string file)
    {
        var lines = new List<string>();
        void Line(string s) { lines.Add(s); File.WriteAllLines(file, lines); }
        var process = Process.GetCurrentProcess();
        Line($"INFO · this PC · {Environment.ProcessorCount} logical processors · {Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0)} GB RAM · Windows {Environment.OSVersion.Version} · render tier {RenderCapability.Tier >> 16}");
        long Retained() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true); }
        string Resources() { process.Refresh(); return $"working set {process.WorkingSet64 / 1048576} MB, handles {process.HandleCount}, GDI {GetGuiResources(process.Handle, 0)}, USER {GetGuiResources(process.Handle, 1)}"; }

        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 900, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        var wait = Stopwatch.StartNew();
        while (!window._ready && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
        var probe = new UiStallProbe(window.Dispatcher);
        async Task Idle() => await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Line("INFO · start · " + Resources());

        // ---- A. A very long workflow in the Studio: open, scroll, select, edit, bulk changes.
        foreach (var count in new[] { 500, 2000 })
        {
            var flow = new Workflow { Name = $"Profile {count} steps" };
            for (var g = 0; g < count / 100; g++) flow.Groups.Add(new StepGroup { Name = $"Group {g + 1}", Color = StepGrouping.Palette[g % StepGrouping.Palette.Count] });
            string[] kinds = ["click", "fill", "wait", "click", "select", "key", "check"];
            for (var i = 0; i < count; i++)
                flow.Steps.Add(new WorkflowStep { Kind = kinds[i % kinds.Length], Label = $"Step {i + 1}", Selector = "#s" + i, Value = i % 7 == 1 ? "value " + i : i % 7 == 5 ? "Enter" : "", GroupId = flow.Groups.Count > 0 && i % 100 < 60 ? flow.Groups[i / 100].Id : "", DelayMs = 0 });
            var before = Retained();
            probe.Start(); var t = Stopwatch.StartNew();
            window.SetWorkflow(flow); await Idle();
            var open = t.ElapsedMilliseconds; var stall = probe.Stop();
            var realized = FindAll<ListBoxItem>(window.StepsList).Count();
            Line($"METRIC · A. {count}-step workflow · open and render · {open} ms · {stall} · list items realised: {realized} of {count} (virtualised: {(realized < count / 2 ? "yes" : "NO")})");
            probe.Start(); t.Restart();
            foreach (var index in new[] { count / 4, count / 2, count - 1, 0 }) { window.StepsList.SelectedItem = flow.Steps[index]; window.StepsList.ScrollIntoView(flow.Steps[index]); await Idle(); }
            Line($"METRIC · A. {count}-step workflow · select and scroll to 4 far steps (editor loads each) · {t.ElapsedMilliseconds} ms · {probe.Stop()}");
            probe.Start(); t.Restart();
            var viewer = FindAll<ScrollViewer>(window.StepsList).First();
            for (var page = 0; page < 40; page++) { viewer.ScrollToVerticalOffset(viewer.VerticalOffset + viewer.ViewportHeight); await Idle(); }
            Line($"METRIC · A. {count}-step workflow · scroll 40 pages · {t.ElapsedMilliseconds} ms ({t.ElapsedMilliseconds / 40.0:0.0} ms/page) · {probe.Stop()}");
            probe.Start(); t.Restart();
            foreach (var step in flow.Steps.Take(200)) step.Enabled = !step.Enabled;
            await Idle();
            Line($"METRIC · A. {count}-step workflow · toggle 200 steps on/off · {t.ElapsedMilliseconds} ms · {probe.Stop()}");
            probe.Start(); t.Restart();
            for (var i = 0; i < 50; i++) { flow.Steps[i * (count / 50)].Label = "Renamed " + i; }
            await Idle();
            Line($"METRIC · A. {count}-step workflow · rename 50 steps · {t.ElapsedMilliseconds} ms · {probe.Stop()}");
            probe.Start(); t.Restart();
            var json = JsonSerializer.Serialize(flow); var copy = JsonSerializer.Deserialize<Workflow>(json)!;
            Line($"METRIC · A. {count}-step workflow · serialise + read back · {t.ElapsedMilliseconds} ms · {json.Length / 1024} KB");
            var previous = new WeakReference(flow);
            window.SetWorkflow(new Workflow { Name = "empty" }); await Idle(); probe.Stop();
            // Do not count the benchmark's own serialisation and source/copy as retained UI state.
            flow=null!; copy=null; json=null!;
            Line($"METRIC · A. {count}-step workflow · retained memory while open → after closing it · {(Retained() - before) / 1048576.0:0.0} MB net managed change after close · previous document alive {previous.IsAlive} · {Resources()}");

        }

        // ---- B. A flood of run-log lines with the Run log open (a long run) and closed.
        foreach (var visible in new[] { true, false })
        {
            window.SideTabs.SelectedItem = visible ? window.LogTab : window.SideTabs.Items[0];
            await Idle();
            probe.Start(); var t = Stopwatch.StartNew();
            for (var i = 0; i < 20000; i++) { window.Log($"Step {i % 400 + 1} 'Click Submit' passed in {i % 97} ms · https://example.test/page/{i}"); if (i % 500 == 0) await Task.Yield(); }
            await Idle();
            if (visible && (window._pendingLog.Count!=0 || window._pendingCharacters!=0 ||
                window.LogBox.Document.Blocks.Count>LogMaxLines ||
                !new System.Windows.Documents.TextRange(window.LogBox.Document.ContentStart,window.LogBox.Document.ContentEnd).Text.Contains("/page/19999")))
                throw new InvalidOperationException("The visible run log did not drain through the final message.");
            if (!visible && (window._pendingLog.Count>LogMaxLines || window._pendingCharacters>LogLimit))
                throw new InvalidOperationException("The hidden log exceeded its retention limit.");
            Line($"METRIC · B. run log · 20,000 lines, log tab {(visible ? "open" : "closed")} · {t.ElapsedMilliseconds} ms ({t.Elapsed.TotalMilliseconds * 1000 / 20000:0} µs/line) · {probe.Stop()} · paragraphs kept {window.LogBox.Document.Blocks.Count} · {Resources()}");
        }
        window.SideTabs.SelectedItem = window.LogTab;
        await Idle();
        window.ClearLog_Click(window,new RoutedEventArgs());
        var longText=string.Concat(Enumerable.Repeat("1234 ",1000));
        for(int i=0;i<60;i++)
        {
            window.Log(longText+"item-"+i);
            window.FlushLog();
        }
        await Idle();
        var displayed=new System.Windows.Documents.TextRange(window.LogBox.Document.ContentStart,window.LogBox.Document.ContentEnd).Text;
        if(window._renderedCharacters>RenderedLogLimit || displayed.Contains("item-0") || !displayed.Contains("item-59") ||
            window.LogBox.Document.Blocks.Count!=window._renderedLengths.Count || window.LogBox.Document.Blocks.LastBlock is not System.Windows.Documents.Paragraph { Inlines.Count: 1 })
            throw new InvalidOperationException("Long messages overflowed the displayed run log or lost the last line.");
        Line($"PASS · Displayed run log bounded at {window._renderedCharacters} characters for 60 long token-heavy messages.");
        window.ClearLog_Click(window,new RoutedEventArgs());
        if(window._renderedLengths.Count!=0 || window._renderedCharacters!=0) throw new InvalidOperationException("Log clear left stale accounting.");
        window.SideTabs.SelectedItem = window.SideTabs.Items[0];

        // ---- C. AI Mode: a long streamed answer, a long conversation, and resizing the panel.
        window.AiMode_Click(window, new RoutedEventArgs()); await Idle();
        var panel = window.AiMode;
        foreach (var size in new[] { 5000, 20000, 60000 })
        {
            probe.Start(); var t = Stopwatch.StartNew();
            var chunk = "The page lists three reports; the quarterly one is not available yet. ";
            for (var sent = 0; sent < size; sent += 24)
            {
                panel.ReportForChecks(new AiModeEvent(AiModeEventKind.Delta, chunk.Substring(sent % (chunk.Length - 24), 24)));
                if (sent % 240 == 0) await Task.Delay(1);   // tokens arrive over time, as from a provider
            }
            panel.ReportForChecks(new AiModeEvent(AiModeEventKind.Message, new string('x', 10)));
            await Idle();
            Line($"METRIC · C. AI Mode · stream a {size:N0}-character answer in 24-character deltas · {t.ElapsedMilliseconds} ms · {probe.Stop()}");
        }
        probe.Start(); var tc = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++) panel.ReportForChecks(new AiModeEvent(AiModeEventKind.Activity, $"Clicked 'Next' ({i}) — done"));
        await Idle();
        Line($"METRIC · C. AI Mode · 200 activity rows · {tc.ElapsedMilliseconds} ms · {probe.Stop()}");
        probe.Start(); tc.Restart();
        for (var i = 0; i < 100; i++) { panel.Width = 340 + (i % 20) * 25; await Idle(); }
        Line($"METRIC · C. AI Mode · 100 panel resizes · {tc.ElapsedMilliseconds} ms ({tc.ElapsedMilliseconds / 100.0:0.0} ms each) · {probe.Stop()}");

        // ---- D. Records: 50,000 records across 20 workflows.
        var flows = Enumerable.Range(0, 20).Select(i => new Workflow { Name = $"Records {i}" }).ToList();
        var write = Stopwatch.StartNew();
        foreach (var f in flows)
            for (var batch = 0; batch < 25; batch++)
                DataArchive.AppendRecords(f, "", DataArchive.Begin(f, "", "data", DateTimeOffset.UtcNow.AddMinutes(-batch)),
                    Enumerable.Range(0, 100).Select(r => new Dictionary<string, object?> { ["name"] = $"Item {batch}-{r}", ["price"] = $"£{r}.99", ["sku"] = $"SKU{f.Name.Length}{batch}{r}", ["note"] = new string('n', 60) }).ToList(), "https://shop.example/list");
        Line($"METRIC · D. records · write 50,000 records (500 appends) · {write.ElapsedMilliseconds} ms");
        var known = flows.Select(f => new RecordsDatabase.Workflow(f.Id, f.Name, [])).ToList();
        var beforeRecords = Retained();
        var tl = Stopwatch.StartNew(); var loaded = RecordsDatabase.Load(known);
        Line($"METRIC · D. records · load 50,000 records from {loaded.Files} files · {tl.ElapsedMilliseconds} ms · held in memory {(Retained() - beforeRecords) / 1048576.0:0.0} MB");
        tl.Restart(); var hits = RecordsDatabase.Query(loaded.Rows, new() { Text = "SKU7" });
        Line($"METRIC · D. records · full-text search · {tl.ElapsedMilliseconds} ms · {hits.Count:N0} hits");
        probe.Start(); tl.Restart();
        var records = new RecordsWindow(known) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var shown = new TaskCompletionSource<bool>(); records.ContentRendered += (_, _) => shown.TrySetResult(true);
        records.Show(); await shown.Task; await records.Loading; await Task.Delay(300); await Idle();
        Line($"METRIC · D. records · Records window with 50,000 rows · open {tl.ElapsedMilliseconds} ms · {probe.Stop()} · rows realised {FindAll<DataGridRow>(records).Count()}");
        records.Close(); await Idle();

        // ---- E. Background run evidence: steps.json written after every step (before → after the incremental writer).
        var evidenceDir = Path.Combine(AppPaths.DataRoot, "profile-evidence"); Directory.CreateDirectory(evidenceDir);
        foreach (var steps in new[] { 200, 1000 })
        {
            var full = new List<object>(); var te = Stopwatch.StartNew(); long bytes = 0;
            for (var i = 0; i < steps; i++)
            {
                full.Add(new { index = i, iteration = 1, Id = Guid.NewGuid().ToString("N"), Kind = "click", status = "Passed", started = DateTimeOffset.UtcNow, finished = DateTimeOffset.UtcNow });
                var text = JsonSerializer.Serialize(full, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(Path.Combine(evidenceDir, "rewrite.json"), text); bytes += text.Length;
            }
            var rewriteMs = te.ElapsedMilliseconds;
            var writer = new EvidenceWriter(Path.Combine(evidenceDir, "incremental.json")); te.Restart(); var list = new List<object>();
            for (var i = 0; i < steps; i++) { list.Add(new { index = i, iteration = 1, Id = Guid.NewGuid().ToString("N"), Kind = "click", status = "Passed", started = DateTimeOffset.UtcNow, finished = DateTimeOffset.UtcNow }); await writer.SaveAsync(list); }
            var incrementalMs = te.ElapsedMilliseconds;
            await writer.DisposeAsync();   // the run ends
            using var check = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(evidenceDir, "incremental.json")));
            Line($"METRIC · E. background evidence · {steps}-step run · rewrite whole file per step (0.13) {rewriteMs} ms, {bytes / 1048576.0:0.0} MB written → incremental append (0.14) {incrementalMs} ms · final file valid JSON with {check.RootElement.GetArrayLength()} entries");
        }

        // ---- F. Open/close windows repeatedly: growth means a leak.
        async Task Cycle(string name, Func<Window> create, int times)
        {
            async Task OpenClose() { var w = create(); w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.Top = -20000; var r = new TaskCompletionSource<bool>(); w.ContentRendered += (_, _) => r.TrySetResult(true); w.Show(); await r.Task; if (w is RecordsWindow rw) await rw.Loading; await Idle(); w.Close(); await Idle(); }
            for (var i = 0; i < 3; i++) await OpenClose();   // warm-up (first-use caches)
            process.Refresh(); var m0 = Retained(); var h0 = process.HandleCount; var g0 = GetGuiResources(process.Handle, 0); var u0 = GetGuiResources(process.Handle, 1);
            var tf = Stopwatch.StartNew();
            for (var i = 0; i < times; i++) await OpenClose();
            process.Refresh(); var m1 = Retained();
            Line($"METRIC · F. open/close {name} ×{times} · {tf.ElapsedMilliseconds / (double)times:0} ms per cycle · retained {(m1 - m0) / 1024.0:+0;-0;0} KB, handles {process.HandleCount - h0:+0;-0;0}, GDI {(int)GetGuiResources(process.Handle, 0) - (int)g0:+0;-0;0}, USER {(int)GetGuiResources(process.Handle, 1) - (int)u0:+0;-0;0}");
        }
        await Cycle("Agents", () => new AiCompletionAgentsWindow(() => (null, "not connected (blocked)")), 30);
        await Cycle("Records", () => new RecordsWindow([]), 30);
        await Cycle("Network & Connections", () => new NetworkConnectionsWindow(null, "Direct"), 30);
        await Cycle("themed dialog", () => UiDialog.Create(null, "Delete the saved workflow Example?", "Delete workflow", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.None, out _), 30);
        // AI Mode panel open/close in the Studio.
        process.Refresh(); var pm0 = Retained(); var ph0 = process.HandleCount; var tp = Stopwatch.StartNew();
        for (var i = 0; i < 30; i++) { window.AiMode_Click(window, new RoutedEventArgs()); await Idle(); }
        process.Refresh();
        Line($"METRIC · F. AI Mode panel toggled ×30 · {tp.ElapsedMilliseconds / 30.0:0} ms per toggle · retained {(Retained() - pm0) / 1024.0:+0;-0;0} KB, handles {process.HandleCount - ph0:+0;-0;0}");

        Line("INFO · end · " + Resources());
        window.Close();
        Line("DONE");
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in FindAll<T>(child)) yield return deeper;
        }
    }
}
