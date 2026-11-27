using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoWeaver;

public partial class MainWindow
{
    /// <summary>
    /// The address bar's site-security icon on real websites, in an isolated off-screen studio: a valid HTTPS certificate,
    /// an expired one and plain HTTP. Writes each verdict to <paramref name="file"/> and a picture of the address bar next
    /// to it. Needs the internet. Run with <c>AutoWeaver.exe --site-security-check</c>.
    /// </summary>
    internal static async Task CheckSiteSecurityAsync(string file)
    {
        var data = Path.Combine(Path.GetTempPath(), "AutoWeaver-site-security-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        // With --with-vpn the check also loads pages through the browsing VPN, which needs the (isolated copy of the) saved servers.
        var withVpn = Environment.GetCommandLineArgs().Contains("--with-vpn");
        if (!withVpn) Services.AppPaths.Override = data;
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1400, Height = 900 };
        var lines = new List<string>();
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            using var lease = await window.StudioLeaseAsync("site security check");
            foreach (var (url, expected, name) in new[]
            {
                ("https://www.wikipedia.org/", SiteSecurityState.Secure, "valid"),
                ("https://expired.badssl.com/", SiteSecurityState.CertificateProblem, "expired"),
                ("http://neverssl.com/", SiteSecurityState.NotSecure, "http"),
            })
            {
                string? error = null;
                try { await window._engine.NavigateAsync(url); } catch (Exception ex) { error = ex.Message; }
                var wait = Stopwatch.StartNew();
                while (window.CurrentSiteSecurity() != expected && wait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);
                var state = window.CurrentSiteSecurity();
                lines.Add($"{(state == expected ? "PASS" : "FAIL")} {url}: {state} (expected {expected}); browser said '{window._browserSecurityState}'; icon {(window.SiteSecurity.Visibility == Visibility.Visible ? window.SiteSecurity.ToolTip : "hidden")}" + (error != null ? $"; navigation: {error}" : ""));
                Snapshot(window.AddressPanel, Path.Combine(Path.GetDirectoryName(file)!, $"site-security-{name}.png"));
            }
        }
        catch (Exception ex) { lines.Add("ERROR " + ex); }
        if (Environment.GetCommandLineArgs().Contains("--http-repeat"))
        {
            // Plain HTTP, again and again (pages, reloads, links): every failure is recorded with its code.
            try
            {
                using var lease = await window.StudioLeaseAsync("site security check (HTTP repeat)");
                var urls = Environment.GetCommandLineArgs().Contains("--unreachable") ? new[] { "http://10.255.255.1/", "http://example.com/" } : new[] { "http://neverssl.com/", "http://example.com/", "http://info.cern.ch/", "http://httpforever.com/" };
                for (var i = 0; i < (urls.Length == 2 ? 2 : 16); i++)
                {
                    var url = urls[i % urls.Length];
                    string? error = null;
                    var t = Stopwatch.StartNew();
                    try { await window._engine.NavigateAsync(url); } catch (Exception ex) { error = ex.Message; }
                    lines.Add($"{(error == null ? "PASS" : "FAIL")} HTTP #{i + 1} {url} in {t.ElapsedMilliseconds} ms: {(error ?? "loaded " + window._engine.CurrentUrl)}");
                    await Task.Delay(i % 3 == 0 ? 6000 : 400);   // some navigations after the connection has been idle a while
                }
            }
            catch (Exception ex) { lines.Add("ERROR (HTTP repeat) " + ex.Message); }
        }
        if (withVpn)
        {
            var log = new List<string>();
            try
            {
                window._engine.Log += message => { lock (log) log.Add(message); };
                var connect = window.TurnOnBrowsingVpnAsync(rotate: false);
                var wait = Stopwatch.StartNew();
                while (!connect.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(120)) await Task.Delay(100);
                lines.Add($"VPN: {window._engine.Vpn.State} {window._engine.Vpn.ProfileName} after {wait.Elapsed.TotalSeconds:0} s");
                using var lease = await window.StudioLeaseAsync("site security check (VPN)");
                foreach (var url in new[] { "http://neverssl.com/", "https://www.wikipedia.org/", "http://example.com/" })
                {
                    string? error = null;
                    try { await window._engine.NavigateAsync(url); } catch (Exception ex) { error = ex.Message; }
                    await Task.Delay(1500);
                    lines.Add($"{(error == null ? "PASS" : "FAIL")} over VPN {url}: {(error ?? "loaded " + window._engine.CurrentUrl)}; icon {window.CurrentSiteSecurity()}");
                }
                window.TurnOffBrowsingVpn();
            }
            catch (Exception ex) { lines.Add("ERROR (VPN) " + ex.Message); }
            lock (log) lines.AddRange(log.TakeLast(40).Select(line => "  log: " + line));
        }
        await File.WriteAllLinesAsync(file, lines);
        window.Close();
        Application.Current.Shutdown(lines.Where(line => !line.StartsWith("  ", StringComparison.Ordinal) && !line.StartsWith("VPN:", StringComparison.Ordinal)).All(line => line.StartsWith("PASS", StringComparison.Ordinal)) ? 0 : 1);

        static void Snapshot(FrameworkElement element, string path)
        {
            element.UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(element);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle((Brush)Application.Current.Resources["Panel"] ?? Brushes.Black, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                context.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            }
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path); encoder.Save(stream);
        }
    }
}
