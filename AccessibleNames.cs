using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>
/// Gives every interactive control an accessible name (what Narrator and UI Automation read) when the screen did not set
/// one: first the control's own text, then the visible label placed before it (the label-above-field pattern used
/// throughout the app), then its tooltip's first phrase. Runs at each control's first layout, so controls created later
/// (cards, rebuilt sections) are covered too. A name set explicitly is never changed.
/// </summary>
internal static class AccessibleNames
{
    // Loaded is only broadcast to elements with a Loaded handler of their own, so a class handler would miss most buttons;
    // SizeChanged is raised for every element on its first layout. Each control is examined once.
    private static readonly DependencyProperty DoneProperty = DependencyProperty.RegisterAttached("AccessibleNameDone", typeof(bool), typeof(AccessibleNames));

    public static void Register()
    {
        foreach (var type in new[] { typeof(ButtonBase), typeof(ComboBox), typeof(TextBox), typeof(PasswordBox), typeof(ListBox), typeof(Slider), typeof(DatePicker) })
            EventManager.RegisterClassHandler(type, FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((sender, _) =>
            {
                var e = (FrameworkElement)sender;
                if ((bool)e.GetValue(DoneProperty)) return;
                e.SetValue(DoneProperty, true);
                Apply(e);
            }));
    }

    internal static void Apply(FrameworkElement e)
    {
        try
        {
            if (e.TemplatedParent is Control) return;   // a part of another control (a combo's toggle, a scrollbar button)
            if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(e)) || AutomationProperties.GetLabeledBy(e) != null) return;
            if (!string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(e)?.GetName())) return;
            var name = e is ContentControl c ? TextOf(c.Content) : null;
            if (string.IsNullOrWhiteSpace(name) && e is TextBox or PasswordBox or ComboBox or ListBox or Slider or DatePicker or CheckBox or RadioButton) name = LabelBefore(e);
            if (string.IsNullOrWhiteSpace(name) && e.ToolTip is string tip) name = FirstPhrase(tip);
            if (string.IsNullOrWhiteSpace(name) && e is CheckBox or ToggleButton) name = LabelAfter(e);
            if (!string.IsNullOrWhiteSpace(name)) AutomationProperties.SetName(e, Clean(name));
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>The first text inside a control's content (a label next to an icon, a card's title).</summary>
    internal static string? TextOf(object? content) => content switch
    {
        string s => s,
        TextBlock t => string.IsNullOrWhiteSpace(t.Text) ? null : t.Text,
        AccessText a => a.Text,
        Panel p => p.Children.OfType<object>().Select(TextOf).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
        Decorator d => TextOf(d.Child),
        ContentControl cc => TextOf(cc.Content),
        _ => null,
    };

    /// <summary>The nearest text block placed before the field in its panel, or before the panel that holds it (two levels).</summary>
    private static string? LabelBefore(FrameworkElement field)
    {
        DependencyObject current = field;
        for (var level = 0; level < 3; level++)
        {
            if ((current as FrameworkElement)?.Parent is not Panel panel) { current = VisualTreeHelper.GetParent(current); if (current == null) return null; continue; }
            var index = panel.Children.IndexOf((UIElement)current);
            if (panel is Grid grid)
            {
                // Grid: the label is to the left in the same row, or above in the same column.
                var row = Grid.GetRow((UIElement)current); var col = Grid.GetColumn((UIElement)current);
                var label = panel.Children.OfType<TextBlock>().Where(t => Grid.GetRow(t) == row && Grid.GetColumn(t) < col).OrderByDescending(Grid.GetColumn).FirstOrDefault()
                         ?? panel.Children.OfType<TextBlock>().Where(t => Grid.GetColumn(t) == col && Grid.GetRow(t) < row).OrderByDescending(Grid.GetRow).FirstOrDefault();
                if (label != null && !string.IsNullOrWhiteSpace(label.Text)) return label.Text;
            }
            for (var i = index - 1; i >= 0 && i >= index - 3; i--)
            {
                var text = panel.Children[i] switch
                {
                    TextBlock t => t.Text,
                    Label l => TextOf(l.Content),
                    Panel p when p.Children.Count > 0 && p.Children[^1] is TextBlock last => last.Text,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(text)) return text;
                if (panel.Children[i] is Control) break;   // another field sits in between: that label is not ours
            }
            current = panel;
        }
        return null;
    }

    /// <summary>A tick box with no text of its own is named by the text right after it (a list row's title).</summary>
    private static string? LabelAfter(FrameworkElement box)
    {
        if (box.Parent is not Panel panel) return null;
        var index = panel.Children.IndexOf(box);
        for (var i = index + 1; i < panel.Children.Count && i <= index + 2; i++)
            if (TextOf(panel.Children[i]) is { Length: > 0 } text) return text;
        return null;
    }

    private static string FirstPhrase(string tip)
    {
        var end = tip.IndexOfAny(['.', ':', '\n', '(']);
        return (end > 3 ? tip[..end] : tip).Trim();
    }

    private static string Clean(string text)
    {
        text = text.Replace('\n', ' ').Trim().TrimEnd('…', '.', ':', ' ');
        return text.Length > 80 ? text[..80] : text;
    }
}
