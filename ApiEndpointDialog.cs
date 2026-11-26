using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public sealed class ApiEndpointDialog : Window
{
    private readonly TextBox _endpoint = new() { MinWidth = 440 };
    private readonly TextBox _preview = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CheckBox _track = new() { Content = "Track this data on Jobs Server", Margin = new Thickness(0, 8, 0, 8) };
    public bool TrackOnJobs => Endpoint.Length > 0 && _track.IsChecked == true;
    public string Endpoint { get; private set; } = "";
    public ApiEndpointDialog(WorkflowStep step, Uri browserProxy)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        System.Windows.Automation.AutomationProperties.SetName(_endpoint, "API endpoint address");
        System.Windows.Automation.AutomationProperties.SetName(_preview, "Response preview");
        Title = "API value · " + step.Label; Width = 580; SizeToContent = SizeToContent.Height;
        MaxHeight = 720; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Get this value from an endpoint", FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Each time this step runs, AutoWeaver makes one GET request and uses the response as its value. Your browser VPN route also applies to this request.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 14) });
        panel.Children.Add(new TextBlock { Text = "Endpoint address", Margin = new Thickness(0, 0, 0, 6) });
        _endpoint.Text = step.ApiEndpoint; _endpoint.ToolTip = "https://your-service.example/value";
        panel.Children.Add(_endpoint);
        _track.IsChecked = step.TrackApiValueOnJobs;
        panel.Children.Add(_track);
        panel.Children.Add(new TextBlock { Text = "When checked, the fetched value is included in the run report, even if a later action fails. Only enable this for data you want stored on Jobs Server.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Plain text is used as returned. A JSON string is unquoted; other JSON stays text. For Press key, return a supported key such as Enter or Control+A. The endpoint address is saved with the workflow; returned values are not saved in the workflow. Checked values are saved in Jobs reports.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 10) });
        var test = new Button { Content = "Test endpoint · fetch one value", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false; _preview.Text = ""; _status.Text = "Requesting a value…";
            try
            {
                using var provider = new ApiValueProvider(browserProxy);
                var value = await provider.FetchAsync(_endpoint.Text.Trim(), step.TimeoutMs, _lifetime.Token);
                if (_lifetime.IsCancellationRequested) return;
                _preview.Text = step.Sensitive ? $"Protected value received · {value.Length} characters" : value;
                _status.Text = "Request succeeded. Replay will request a fresh value.";
            }
            catch (OperationCanceledException) { if (!_lifetime.IsCancellationRequested) _status.Text = "Request cancelled."; }
            catch (Exception ex) { if (!_lifetime.IsCancellationRequested) _status.Text = ex.Message; }
            finally { test.IsEnabled = true; }
        };
        panel.Children.Add(test); panel.Children.Add(_preview); panel.Children.Add(_status);
        var buttons = new WrapPanel { Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        if (step.IsApiValue)
        {
            var remove = new Button { Content = "Use a fixed value", Margin = new Thickness(0, 0, 8, 0) };
            remove.Click += (_, _) => { Endpoint = ""; DialogResult = true; }; buttons.Children.Add(remove);
        }
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var apply = new Button { Content = "Connect endpoint", IsDefault = true }; apply.SetResourceReference(StyleProperty, "Primary");
        apply.Click += (_, _) =>
        {
            try { Endpoint = _endpoint.Text.Trim(); ApiValueProvider.ValidateEndpoint(Endpoint); DialogResult = true; }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(apply); panel.Children.Add(buttons);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Closed += (_, _) => { _lifetime.Cancel(); _preview.Clear(); };
    }
}
