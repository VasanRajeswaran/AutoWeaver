using System.Windows;
using System.Windows.Controls;

namespace AutoWeaver;

public sealed class DeleteWorkflowsWindow : Window
{
    public bool DeleteAll { get; private set; }
    public DeleteWorkflowsWindow(string name, string? path, int count)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "Delete Workflows"; Width = 560; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = HostableWindow.PagePadding };
        body.Children.Add(UiTheme.Help("Delete removes the actual workflow file, its recovery copy and its schedule. This cannot be undone. Active playback will be stopped first."));
        body.Children.Add(UiTheme.Body(name + (path == null ? " (not saved)" : "\n" + path)));
        var selected = UiTheme.Button("Delete Workflow", () => { DeleteAll = false; DialogResult = true; });
        var all = UiTheme.Button("Delete All Workflows", () => { DeleteAll = true; DialogResult = true; });
        all.IsEnabled = count > 0; all.ToolTip = "Delete the " + count + " workflow files listed in the library.";
        var cancel = UiTheme.Button("Cancel", () => DialogResult = false); cancel.IsCancel = true;
        body.Children.Add(UiTheme.ActionRow(selected, all, cancel)); Content = body;
    }
}
