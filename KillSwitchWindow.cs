using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Tools › Network kill switch: the built-in preflight, preview, installation and emergency disable of the Windows
/// Firewall kill switch. Read-only actions run in this process; Install and Emergency disable run in a separate
/// AutoWeaver process started with administrator rights (Windows asks first), and stream their progress here.
/// </summary>
public sealed class KillSwitchWindow : Window
{
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 12) };
    private readonly TextBox _output = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, AcceptsReturn = true
    };
    private readonly List<Button> _actions = new();
    private bool _busy;
    private static string Engines => EngineStore.Root;
    private static string App => KillSwitch.DefaultApp;

    public KillSwitchWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Network kill switch"; Width = 980; Height = 760; MinWidth = 700; MinHeight = 500; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var grid = new Grid { Margin = new Thickness(24, 20, 24, 20) };
        for (var i = 0; i < 5; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var title = new TextBlock { Text = "Network kill switch", FontSize = 22, FontWeight = FontWeights.SemiBold };
        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = (Brush)Application.Current.Resources["Muted"],
            Text = "Windows Firewall blocks AutoWeaver's own browsers from every address except the local VPN gateway, so nothing can leave outside the VPN even if a browser misbehaves. " +
                   "Only AutoWeaver's executables get rules; the VPN client, your own browsers, other apps and Remote Desktop are untouched. " +
                   "Preflight and Preview change nothing. Install verifies everything and undoes it all if any check fails. Emergency disable removes it at once."
        };
        Grid.SetRow(title, 0); Grid.SetRow(hint, 1); grid.Children.Add(title); grid.Children.Add(hint);
        var top = new StackPanel(); top.Children.Add(_state);
        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var admin = new CheckBox { Content = "Preflight as administrator (checks the batch-logon right)", Margin = new Thickness(0, 0, 16, 8), VerticalAlignment = VerticalAlignment.Center };
        var vpn = new CheckBox { Content = "Include real-VPN leak checks (both engines, a few minutes)", Margin = new Thickness(0, 0, 16, 8), VerticalAlignment = VerticalAlignment.Center };
        admin.SetResourceReference(ForegroundProperty, "Text"); vpn.SetResourceReference(ForegroundProperty, "Text");
        Button Action(string text, Func<Task> run, bool primary = false, bool danger = false)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
            b.SetResourceReference(StyleProperty, primary ? "Primary" : danger ? "Danger" : "Secondary");
            b.Click += async (_, _) => { if (_busy) return; SetBusy(true); try { await run(); } catch (Exception ex) { _output.Text += Environment.NewLine + "Failed: " + ex.Message; } finally { SetBusy(false); Refresh(); } };
            _actions.Add(b); buttons.Children.Add(b); return b;
        }
        Action("Run preflight", async () =>
        {
            if (admin.IsChecked == true) { await RunElevatedAsync("--server-preflight" + (vpn.IsChecked == true ? " --vpn" : ""), report: true); return; }
            _output.Text = "Preflight running (read-only)…" + Environment.NewLine;
            var report = await Task.Run(() => ServerPreflight.RunAsync(App, Engines, AppPaths.DataRoot, vpn.IsChecked == true, line => Dispatcher.Invoke(() => Append(line))));
            _output.Text = report;
        });
        Action("Preview changes", async () => { _output.Text = await Task.Run(() => KillSwitch.Preview(Engines, App)); });
        Action("Install kill switch", async () =>
        {
            var preview = (await Task.Run(() => KillSwitch.Preconditions(Engines, App))).Where(p => !p.Ok).ToList();   // off the UI thread (0.20.0)
            if (preview.Count > 0) { _output.Text = "Not ready to install:" + Environment.NewLine + string.Join(Environment.NewLine, preview.Select(p => "  STOP  " + p.Line)); return; }
            if (UiDialog.Show(this,
                    "This changes Windows Firewall on this computer:\n\n" +
                    "• block rules for AutoWeaver's own browsers and helpers (nothing else),\n" +
                    "• a SYSTEM task that keeps them current after browser updates,\n" +
                    "• the machine policy that makes protected browsers start only with verified rules.\n\n" +
                    "Then both real-VPN leak checks and Remote Desktop are verified. If anything fails, all of it is undone.\n" +
                    "Keep another way into this server (console) for the first activation.\n\nWindows will ask for administrator permission. Install now?",
                    "Install network kill switch", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await RunElevatedAsync("--kill-switch-install");
        }, primary: true);
        Action("Emergency disable", async () =>
        {
            if (UiDialog.Show(this, "Remove the kill switch now? The sync task is removed first, then every AutoWeaver block rule, then the machine policy.\n\nBrowsers keep using the VPN gateway, which still blocks when the VPN is down; nothing switches to your normal connection.\n\nWindows will ask for administrator permission.",
                    "Emergency disable", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await RunElevatedAsync("--kill-switch-disable");
        }, danger: true);
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(0, 0, 8, 8) };
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);
        top.Children.Add(buttons);
        var options = new WrapPanel(); options.Children.Add(admin); options.Children.Add(vpn); top.Children.Add(options);
        Grid.SetRow(top, 2); grid.Children.Add(top);
        Grid.SetRow(_output, 3); grid.Children.Add(_output);
        var footer = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Foreground = (Brush)Application.Current.Resources["Muted"],
            Text = "If AutoWeaver cannot start, the same rollback needs only Windows: scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 (run as administrator)."
        };
        Grid.SetRow(footer, 4); grid.Children.Add(footer);
        Content = grid;
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        Refresh();
        _output.Text = "Choose Run preflight or Preview changes. Neither changes anything on this computer.";
    }

    private void Append(string line) { _output.AppendText(line + Environment.NewLine); _output.ScrollToEnd(); }
    private void SetBusy(bool busy) { _busy = busy; foreach (var b in _actions) b.IsEnabled = !busy; }
    // Off the UI thread, one at a time (0.20.0): reading the firewall rules crosses into the firewall service; the window
    // never blocks on it and never starts a second read while one runs.
    private int _refreshing;
    private async void Refresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try { _state.Text = await Task.Run(() => KillSwitch.GetState(Engines, App).Describe()) + $" (checked {DateTime.Now:HH:mm:ss})"; }
        catch (Exception ex) { _state.Text = "Kill switch state could not be read: " + ex.Message; }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    /// <summary>Starts this AutoWeaver elevated (Windows asks) and shows its log as it is written.</summary>
    private async Task RunElevatedAsync(string command, bool report = false)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        // A preflight leaves the engines folder untouched (its own before/after comparison covers it): log to TEMP.
        var log = Path.Combine(report ? Path.GetTempPath() : Engines, $"kill-switch-{command.Split(' ')[0].TrimStart('-')}-{stamp}.log");
        var output = Path.Combine(Path.GetTempPath(), $"aw-preflight-{stamp}.txt");
        if (!report) Directory.CreateDirectory(Engines);
        var args = $"{command} --engines \"{Engines}\" --app \"{App}\" --log \"{log}\"" + (report ? $" --out \"{output}\"" : "");
        _output.Text = $"Starting with administrator rights: AutoWeaver.exe {args}{Environment.NewLine}";
        Process process;
        try { process = Process.Start(new ProcessStartInfo(App, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!; }
        catch (System.ComponentModel.Win32Exception) { Append("Administrator permission was not given. Nothing was changed."); return; }
        using var owned = process;   // 0.20.4: the process handle was never released
        var shown = 0;
        while (!process.HasExited)
        {
            await Task.Delay(500);
            shown = Tail(log, shown);
        }
        Tail(log, shown);
        if (report && File.Exists(output)) { _output.Text = await File.ReadAllTextAsync(output); return; }
        Append(process.ExitCode == 0 ? "Finished successfully." : $"Finished with exit code {process.ExitCode} (see the lines above). Log: {log}");
    }

    private int Tail(string log, int shown)
    {
        try
        {
            if (!File.Exists(log)) return shown;
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines.Skip(shown)) Append(line);
            return lines.Length;
        }
        catch (IOException) { return shown; }
    }
}
