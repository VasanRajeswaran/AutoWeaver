using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Services;

namespace AutoWeaver;

public sealed class DisplayDriverWindow : Window
{
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12), Text = "Checking this computer" };
    private readonly TextBox _log = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 115, MaxHeight = 190 };
    private readonly ComboBox _resolution = new() { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 12) };
    private readonly Button _install = new() { Content = "Install Display Driver", IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _refresh = new() { Content = "Refresh check" };
    private readonly Button _close = new() { Content = "Close", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
    private bool _busy;

    public DisplayDriverWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Install Display Driver";
        Width = 680; Height = 680; MinWidth = 600; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Install Display Driver", FontSize = 24, FontWeight = FontWeights.SemiBold });
        AddText("Custom setup for a persistent Windows virtual display. Choose one monitor resolution; setup downloads and verifies the display driver, then asks Windows to install it.", 12);
        AddText($"Virtual Display Driver {DisplayDriverInstaller.Release} · SignPath Foundation\nOne monitor · 60 Hz · x64 Windows", 12);
        var links = new WrapPanel { Margin = new Thickness(0, 8, 0, 12) };
        Link(links, "Driver source & licence", DisplayDriverInstaller.SourceUrl);
        Link(links, "Microsoft runtime", "https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist");
        panel.Children.Add(links);
        panel.Children.Add(new TextBlock { Text = "Virtual monitor resolution" });
        _resolution.Items.Add("1920x1080"); _resolution.Items.Add("2560x1440"); _resolution.Items.Add("1280x720"); _resolution.SelectedIndex = 0;
        panel.Children.Add(_resolution);
        AddText("Installation may briefly refresh your displays. Windows may request a driver-publisher confirmation or a restart. Finish any active workflows before continuing.", 0);
        AddText("This creates a Windows display. It does not switch workflows out of headless mode or guarantee that websites will stop detecting a VM. Windows Server 2025 needs validation on your VPS.", 10);
        panel.Children.Add(_status); panel.Children.Add(_log);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(_refresh); buttons.Children.Add(_close); buttons.Children.Add(_install);
        _install.SetResourceReference(StyleProperty, "Primary"); panel.Children.Add(buttons);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) => await RefreshAsync();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _close.Click += (_, _) => Close();
        _install.Click += async (_, _) => await InstallAsync();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };

        void AddText(string text, double top) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) });
    }

    private void Link(Panel panel, string label, string url)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(8, 4, 8, 4) };
        button.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { _status.Text = "Could not open the link: " + ex.Message; }
        };
        panel.Children.Add(button);
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true; _install.IsEnabled = _refresh.IsEnabled = false;
        try
        {
            var status = await Task.Run(DisplayDriverInstaller.Inspect);
            _status.Text = status.Message; _install.IsEnabled = status.CanInstall;
        }
        catch (Exception ex) { _status.Text = "Could not check the display driver: " + ex.Message; }
        finally { _busy = false; _refresh.IsEnabled = true; }
    }

    private async Task InstallAsync()
    {
        if (_busy) return;
        _busy = true; _install.IsEnabled = _refresh.IsEnabled = _resolution.IsEnabled = _close.IsEnabled = false;
        _status.Text = "Installing… Keep this window open until Windows finishes.";
        try
        {
            var progress = new Progress<string>(text => { _log.Text = text; _log.ScrollToEnd(); });
            var code = await DisplayDriverInstaller.InstallAsync((string)_resolution.SelectedItem, progress);
            _status.Text = DisplayDriverInstaller.ResultMessage(code);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { _status.Text = "Installation cancelled at the Windows administrator prompt. No driver was installed."; }
        catch (Exception ex) { _status.Text = "Installation stopped: " + ex.Message; }
        finally
        {
            _busy = false; _refresh.IsEnabled = _resolution.IsEnabled = _close.IsEnabled = true;
            // A fresh device check is required before enabling another attempt.
        }
    }
}
