using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Services;

namespace AutoWeaver;

public sealed class HostedModelWindow : HostableWindow
{
    public HostedModelWindow(string? settingsPath = null)
    {
        SetResourceReference(StyleProperty, typeof(Window)); Title = "AutoWeaver · Autonomous task AI"; Width = 680; Height = 650; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var store = new HostedModelStore(settingsPath); var settings = store.Load();
        var panel = new StackPanel { Margin = new Thickness(24) }; Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(UiTheme.PageTitle("Autonomous task AI"));
        panel.Children.Add(new TextBlock { Text = "Use an HTTPS Chat Completions endpoint with strict JSON-schema support. Configure your provider's model ID and API key here. The key is encrypted for this Windows account.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 14) });
        var enabled = new CheckBox { Content = "Enable hosted AI", IsChecked = settings.Enabled }; panel.Children.Add(enabled);
        TextBox Field(string title, string value) { panel.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 14, 0, 5) }); var box = new TextBox { Text = value }; panel.Children.Add(box); return box; }
        var endpoint = Field("Endpoint", settings.Endpoint); var model = Field("Model ID (from your provider)", settings.Model);
        panel.Children.Add(new TextBlock { Text = settings.ProtectedKey.Length > 0 ? "API key (saved; leave blank to keep it)" : "API key", Margin = new Thickness(0, 14, 0, 5) });
        var key = new PasswordBox { Padding = new Thickness(8) }; panel.Children.Add(key);
        var limit = Field("Maximum model calls per run (1–200)", settings.MaximumCallsPerRun.ToString());
        panel.Children.Add(new TextBlock { Text = "AI is opt-in per workflow and runs in the background browser. It sends your task and visible control labels to this provider, through that run's selected browser connection. Input values, cookies and screenshots are excluded from the observation inventory; visible labels can still contain private page information. Provider usage charges apply.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) }; panel.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) }; panel.Children.Add(buttons);
        var clear = new Button { Content = "Remove key", Margin = new Thickness(0, 0, 8, 0) }; buttons.Children.Add(clear);
        clear.Click += (_, _) => { settings.Enabled = false; settings.ProtectedKey = []; enabled.IsChecked = false; key.Clear(); store.Save(settings, ""); status.Text = "Saved key removed; hosted AI disabled."; };
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        var save = new Button { Content = "Save connection", IsDefault = true }; buttons.Children.Add(save);
        save.Click += (_, _) =>
        {
            try { settings.Endpoint = endpoint.Text.Trim(); settings.Model = model.Text.Trim(); settings.Enabled = enabled.IsChecked == true; settings.MaximumCallsPerRun = int.Parse(limit.Text); store.Save(settings, key.Password.Length > 0 ? key.Password : null); key.Clear(); Accept("Autonomous task AI connection saved."); status.Text = IsHosted ? "Saved." : status.Text; }
            catch (Exception ex) { status.Text = ex.Message; }
        };
    }
}
