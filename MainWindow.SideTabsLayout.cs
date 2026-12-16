using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace AutoWeaver;

/// <summary>
/// Responsive side-panel tabs (0.20.1). The Steps / Variables / Network / Run log segments share the panel's width
/// equally, so a narrow panel used to cut their headers off, the step count first. Each header now gives way in order:
/// the icon goes first, then the label (which stays the tab's tooltip and accessible name), and at the very narrowest
/// a tab with a count shows just the count. A count or status badge is never cut off.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<FrameworkElement, double> _tabPartWidths = new();

    private void InitializeSideTabsLayout()
    {
        SideTabs.SizeChanged += (_, _) => FitSideTabHeaders();
        SideTabs.Loaded += (_, _) => FitSideTabHeaders();
        // A longer count ("9" → "128") needs more room: fit again whenever it changes.
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))?.AddValueChanged(StepCount, (_, _) => FitSideTabHeaders());
    }

    private void FitSideTabHeaders()
    {
        var tabs = SideTabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible).ToList();
        if (tabs.Count == 0 || SideTabs.ActualWidth <= 0) return;
        // The track: 6 px margin and 3 px padding each side plus its 1 px border; each segment: 1 px margin and the
        // header's 6 px padding each side.
        var perTab = (SideTabs.ActualWidth - 20) / tabs.Count - 14;
        foreach (var tab in tabs)
        {
            if (tab.Header is not Panel header) continue;
            var parts = header.Children.OfType<FrameworkElement>().ToList();
            var label = parts.OfType<TextBlock>().FirstOrDefault();
            var icon = parts.FirstOrDefault(p => p != label && parts.IndexOf(p) < (label == null ? 1 : parts.IndexOf(label)));
            var badges = parts.Where(p => p != label && p != icon).ToList();
            double Natural(FrameworkElement part)
            {
                // Measured while shown; a hidden part keeps the width it had when it was last shown.
                if (part.Visibility == Visibility.Visible)
                {
                    part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    // WPF includes both margins in DesiredSize.
                    _tabPartWidths[part] = part.DesiredSize.Width;
                }
                return _tabPartWidths.TryGetValue(part, out var width) ? width : 0;
            }
            var badgeWidth = badges.Sum(Natural);
            var iconWidth = icon == null ? 0 : Natural(icon);
            var labelWidth = label == null ? 0 : Natural(label);
            var showLabel = label == null || badgeWidth + labelWidth <= perTab;
            // With its label: the icon only if all three fit. Without: the icon if it fits beside the badge; a tab with no
            // badge always keeps its icon, so every tab still shows what it is (the label is its tooltip).
            var showIcon = showLabel ? badgeWidth + iconWidth + labelWidth <= perTab : badgeWidth == 0 || badgeWidth + iconWidth <= perTab;
            if (icon != null) icon.Visibility = showIcon ? Visibility.Visible : Visibility.Collapsed;
            if (label != null)
            {
                label.Visibility = showLabel ? Visibility.Visible : Visibility.Collapsed;
                tab.ToolTip = showLabel ? null : label.Text;
            }
        }
    }
}
