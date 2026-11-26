using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AutoWeaver;

/// <summary>
/// Responsive Studio layout for small or high-scaling screens (a 1080p screen at 200% is 960x516 logical pixels):
/// the toolbar first drops its button labels (icons, tooltips and accessible names stay), then moves the address bar
/// to its own row, so no command or the address bar is ever pushed out of reach; the step editor gives up height
/// before the step list disappears.
/// </summary>
public partial class MainWindow
{
    // Logical widths (scale-independent) measured at 100%: labels need ~1060 px with the address bar; icons only ~700.
    private const double ToolbarLabelsWidth = 1060, ToolbarOneRowWidth = 700;
    private bool? _toolbarCompact, _toolbarTwoRows;
    /// <summary>Layout checks host windows that need a running Studio engine (browser settings).</summary>
    internal bool ReadyForChecks => _ready;
    internal Services.BrowserAutomation EngineForChecks => _engine;
    private double _preferredEditorHeight = 300;

    private void ToolbarBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var width = ToolbarBar.ActualWidth;
        // Hysteresis of 24 px so a window edge near a threshold does not make the toolbar flicker between layouts.
        var compact = _toolbarCompact == true ? width < ToolbarLabelsWidth + 24 : width < ToolbarLabelsWidth;
        var twoRows = _toolbarTwoRows == true ? width < ToolbarOneRowWidth + 24 : width < ToolbarOneRowWidth;
        if (compact != _toolbarCompact) { _toolbarCompact = compact; SetToolbarLabels(!compact); }
        if (twoRows != _toolbarTwoRows) { _toolbarTwoRows = twoRows; SetAddressRow(twoRows); }
    }

    private void SetToolbarLabels(bool visible)
    {
        foreach (var button in ToolbarLeft.Children.OfType<Button>())
        {
            if (button.Content is not StackPanel panel) continue;
            foreach (var label in panel.Children.OfType<TextBlock>())
            {
                if (string.IsNullOrEmpty(AutomationProperties.GetName(button))) AutomationProperties.SetName(button, label.Text);
                label.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void SetAddressRow(bool ownRow)
    {
        ToolbarDock.Children.Remove(AddressPanel);
        if (ownRow)
        {
            // Docked first, at the bottom, it takes the full width of a second row under the commands.
            DockPanel.SetDock(AddressPanel, Dock.Bottom); AddressPanel.Margin = new Thickness(0, 4, 0, 0);
            ToolbarDock.Children.Insert(0, AddressPanel); ToolbarDock.LastChildFill = false;
        }
        else
        {
            AddressPanel.ClearValue(DockPanel.DockProperty); AddressPanel.Margin = new Thickness(6, 0, 6, 0);
            ToolbarDock.Children.Add(AddressPanel); ToolbarDock.LastChildFill = true;
        }
    }

    private void StepSplitter_DragCompleted(object sender, DragCompletedEventArgs e) => _preferredEditorHeight = StepEditorRow.ActualHeight;

    /// <summary>The editor keeps the height the user chose when there is room, and shrinks (to 90 px) when there is not.</summary>
    private void StepsGrid_SizeChanged(object sender, SizeChangedEventArgs e) { if (e.HeightChanged) FitStepEditor(); }

    private bool _fitHooked;
    private void FitStepEditor()
    {
        // Measured against the window's root, not the grid: a grid squeezed below its minimum keeps reporting that minimum.
        if (Content is not FrameworkElement root || StepsGrid.RowDefinitions.Count < 4 || !StepsGrid.IsVisible) return;
        if (!_fitHooked) { _fitHooked = true; root.SizeChanged += (_, _) => FitStepEditor(); }
        var top = StepsGrid.TranslatePoint(new Point(0, 0), root).Y;
        var statusBar = root is Grid g && g.RowDefinitions.Count > 0 ? g.RowDefinitions[^1].ActualHeight : 22;
        var room = root.ActualHeight - statusBar - top - StepsGrid.RowDefinitions[0].ActualHeight - 5 - StepsGrid.RowDefinitions[1].MinHeight;
        var height = Math.Max(StepEditorRow.MinHeight, Math.Min(_preferredEditorHeight, room));
        if (Math.Abs(height - StepEditorRow.ActualHeight) > 0.5) StepEditorRow.Height = new GridLength(height);
    }
}
