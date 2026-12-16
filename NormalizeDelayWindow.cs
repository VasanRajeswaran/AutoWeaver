using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace AutoWeaver;

public sealed class NormalizeDelayWindow : Window
{
    public int DelayMs { get; private set; } = 1000;
    public NormalizeDelayWindow(int count)
    {
        Title = "Normalize Delay In All Steps";
        SetResourceReference(StyleProperty, typeof(Window));
        Width = 440; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(UiTheme.Body($"Set one delay for all {count} steps, including grouped, nested and disabled steps."));
        var label = UiTheme.Help("Delay (milliseconds)"); label.Margin = new Thickness(0,16,0,4); panel.Children.Add(label);
        var value = new TextBox { Text = "1000", Name = "DelayInput" };
        AutomationProperties.SetName(value, "Delay in milliseconds"); panel.Children.Add(value);
        var help = UiTheme.Help("1,000 ms = 1 second. Wait steps also use this value as their duration."); help.Margin = new Thickness(0,8,0,0); panel.Children.Add(help);
        var error = UiTheme.Help(""); error.SetResourceReference(TextBlock.ForegroundProperty, "Error"); error.Visibility = Visibility.Collapsed; panel.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,16,0,0) };
        var cancel = UiTheme.Button("Cancel", () => DialogResult = false); cancel.IsCancel = true; cancel.Margin = new Thickness(0,0,8,0); buttons.Children.Add(cancel);
        var apply = UiTheme.Button("Apply To All Steps", () =>
        {
            if (!int.TryParse(value.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var delay) || delay < 0 || delay > 3600000)
            { error.Text = "Enter a whole number from 0 to 3600000 ms."; error.Visibility = Visibility.Visible; value.Focus(); return; }
            DelayMs = delay; DialogResult = true;
        });
        apply.IsDefault = true; buttons.Children.Add(apply); panel.Children.Add(buttons); Content = panel;
        Loaded += (_, _) => { value.Focus(); value.SelectAll(); };
    }
}
