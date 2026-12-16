using System.Windows;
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
    private bool? _toolbarTwoRows;
    private int _toolbarDensity = -1;
    /// <summary>Layout checks host windows that need a running Studio engine (browser settings).</summary>
    internal bool ReadyForChecks => _ready;
    internal Services.BrowserAutomation EngineForChecks => _engine;
    private double _preferredEditorHeight = 300;

    private void ToolbarBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var width = ToolbarBar.ActualWidth;
        // Reserve space for "Finish recording", the AI state and a usable address field.
        var twoRows = width < (_toolbarTwoRows == true ? 820 : 800);
        if (twoRows != _toolbarTwoRows) { _toolbarTwoRows = twoRows; _toolbarDensity = -1; SetAddressRow(twoRows); }
        var space = width - (twoRows ? 0 : 380);
        var density = space >= 770 ? 3 : space >= 635 ? 2 : space >= 545 ? 1 : 0;
        if (_toolbarDensity == density) return;
        _toolbarDensity = density;
        void Label(Button button, bool visible)
        {
            if (button.Content is StackPanel panel)
                foreach (var text in panel.Children.OfType<TextBlock>())
                    text.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        Label(RecordButton, density >= 1);
        Label(RunButton, density >= 1);
        Label(InspectButton, density >= 2);
        Label(RunDebugButton, density >= 2);
        Label(AiModeButton, density >= 3);
        Label(ReviewDebugButton, density >= 3);
        Label(LocalPageButton, twoRows || density >= 3);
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
