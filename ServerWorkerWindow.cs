using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Services;
namespace AutoWeaver;
public sealed class ServerWorkerWindow : Window
{
    public ServerWorkerWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Install server worker"; Width = 620; Height = 490; SizeToContent = SizeToContent.Manual;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Install server worker", FontSize = 23, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "Run scheduled workflows after Windows sign-out. The server worker starts with Windows and remains active when the desktop app closes. Keep this release folder in its current location.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,16) });
        panel.Children.Add(new TextBlock { Text = "Windows account" });
        panel.Children.Add(new TextBox { Text = ServerWorkerInstaller.Account, IsReadOnly = true, Margin = new Thickness(0,6,0,12) });
        panel.Children.Add(new TextBlock { Text = "Account password (not a Windows Hello PIN)" });
        var password = new PasswordBox { Margin = new Thickness(0,6,0,12) }; panel.Children.Add(password);
        panel.Children.Add(new TextBlock { Text = "Windows Task Scheduler stores the credentials. AutoWeaver does not save or log your password. Installation uses the same account as your encrypted VPN settings.", TextWrapping = TextWrapping.Wrap });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,12) }; panel.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(0,0,8,0) };
        var install = new Button { Content = "Install and start", IsDefault = true }; install.SetResourceReference(StyleProperty,"Primary");
        buttons.Children.Add(close); buttons.Children.Add(install); panel.Children.Add(buttons); Content = panel;
        var busy = false;
        Closing += (_, e) => { if (busy) e.Cancel = true; else password.Clear(); };
        install.Click += async (_, _) =>
        {
            busy = true; install.IsEnabled = close.IsEnabled = password.IsEnabled = false;
            status.Text = "Installing server worker…";
            var secret = password.Password; password.Clear();
            try
            {
                // Starting with Windows needs administrator rights: without them, Windows asks (UAC) and an elevated AutoWeaver installs.
                if (KillSwitch.IsAdministrator()) { await ServerWorkerInstaller.InstallAsync(secret); status.Text = "Server worker installed and start requested. Check Background runs for its heartbeat before signing out."; }
                else { status.Text = "Windows will ask for administrator permission (needed once, so the worker starts with Windows)…"; status.Text = await ServerWorkerInstaller.InstallElevatedAsync(secret); }
            }
            catch (Exception ex) { status.Text = ex is InvalidOperationException ? ex.Message : ServerWorkerInstaller.DescribeFailure(ex.HResult); }
            finally { secret = ""; busy = false; install.IsEnabled = close.IsEnabled = password.IsEnabled = true; }
        };
    }
}
