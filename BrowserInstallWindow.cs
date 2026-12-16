using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Shown when AutoWeaver starts without its browsers: one Install button, the download's progress, then AutoWeaver restarts
/// by itself (<see cref="MainWindow"/> does that when <see cref="EngineInstaller.Finished"/> is raised).
/// </summary>
public sealed class BrowserInstallWindow : Window
{
    private readonly TextBlock _text = UiTheme.Body("");
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Button _install, _later;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _started;

    public BrowserInstallWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "Install Browsers"; Width = 480; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        _text.TextWrapping = TextWrapping.Wrap;
        _install = UiTheme.Button("Install", Install, "primary"); _install.IsDefault = true; _install.MinWidth = 90;
        _later = UiTheme.Button("Later", Close); _later.IsCancel = true; _later.MinWidth = 90; _later.Margin = new Thickness(0);
        var buttons = UiTheme.ActionRow(_install, _later);
        buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 20, 0, 0);
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        body.Children.Add(_text); body.Children.Add(_bar); body.Children.Add(buttons);
        Content = body;
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => _timer.Stop();
        _timer.Start();
        Refresh();
    }

    private void Install() { _started = true; _ = EngineInstaller.Start(); Refresh(); }

    private void Refresh()
    {
        var running = EngineInstaller.Running;
        _bar.IsIndeterminate = running && EngineInstaller.ProgressPercent == 0;
        _bar.Value = EngineInstaller.ProgressPercent;
        _bar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _install.IsEnabled = !running;
        _later.Content = running || EngineInstaller.RestartNeeded ? "Close" : "Later";
        _text.Text = running ? EngineInstaller.Status + "\n\nAutoWeaver restarts by itself when this is done. You can close this window; the installation continues."
            : EngineInstaller.Error is { } error ? "The browsers could not be installed. " + error
            : _started ? "The browsers are ready. AutoWeaver restarts after installation when no workflow or editor is active."
            : "Install the latest stable browsers. AutoWeaver downloads and installs them, then restarts automatically.";
        _install.Content = EngineInstaller.Error != null ? "Try again" : "Install";
        if (_started && !running && EngineInstaller.Error == null) _install.IsEnabled = false;
    }
}
