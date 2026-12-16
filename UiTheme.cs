using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>The faint top-edge highlight of a tactile control, set per button variant by the design system.</summary>
public static class Tactile
{
    public static readonly DependencyProperty HighlightProperty = DependencyProperty.RegisterAttached("Highlight", typeof(Brush), typeof(Tactile), new FrameworkPropertyMetadata(Brushes.Transparent));
    public static Brush GetHighlight(DependencyObject d) => (Brush)d.GetValue(HighlightProperty);
    public static void SetHighlight(DependencyObject d, Brush value) => d.SetValue(HighlightProperty, value);
}

/// <summary>Statuses shown the same way everywhere: always text plus colour (never colour alone).</summary>
public enum UiStatus { Neutral, Success, Warning, Error, Info, Running, Accent }

/// <summary>
/// The design system for windows built in code: tokens and shared components from Themes/DesignSystem.xaml. Screens
/// use these instead of colour literals or one-off controls, so one token change reaches every window.
/// </summary>
public static class UiTheme
{
    private static T R<T>(string key) where T : class => (T)Application.Current.Resources[key];
    public static Brush Text => R<Brush>("Text");
    public static Brush Muted => R<Brush>("Muted");
    public static Brush Dim => R<Brush>("Dim");
    public static Brush Accent => R<Brush>("Accent");
    public static Brush AccentText => R<Brush>("AccentText");
    public static Brush Success => R<Brush>("Success");
    public static Brush Warning => R<Brush>("Warning");
    public static Brush Error => R<Brush>("Error");
    public static Brush Info => R<Brush>("Info");
    public static Brush Panel => R<Brush>("Panel");
    public static Brush Raised => R<Brush>("Raised");
    public static Brush Chrome => R<Brush>("Chrome");
    public static Brush Line => R<Brush>("Line");
    public static Brush Divider => R<Brush>("Divider");

    /// <summary>The colour of a token (for code that needs a Color, e.g. a tinted background).</summary>
    public static Color C(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;

    public static Brush ForStatus(UiStatus s) => s switch
    {
        UiStatus.Success => Success, UiStatus.Warning => Warning, UiStatus.Error => Error, UiStatus.Info => Info,
        UiStatus.Running or UiStatus.Accent => AccentText, _ => Muted,
    };
    public static Brush BackgroundFor(UiStatus s) => s switch
    {
        UiStatus.Success => R<Brush>("SuccessBg"), UiStatus.Warning => R<Brush>("WarningBg"), UiStatus.Error => R<Brush>("ErrorBg"),
        UiStatus.Info => R<Brush>("InfoBg"), UiStatus.Running or UiStatus.Accent => R<Brush>("AccentBg"), _ => R<Brush>("Raised"),
    };

    /// <summary>The face of a banner or notice in a status: the tint, lighter at the top and darker at the bottom.</summary>
    public static Brush BannerFor(UiStatus s) => s switch
    {
        UiStatus.Success => R<Brush>("Banner.Success"), UiStatus.Warning => R<Brush>("Banner.Warning"), UiStatus.Error => R<Brush>("Banner.Error"),
        UiStatus.Info => R<Brush>("Banner.Info"), UiStatus.Running or UiStatus.Accent => R<Brush>("Banner.Accent"), _ => R<Brush>("Raised"),
    };

    /// <summary>A notice face in any status colour: the tint, lighter at the top (topAlpha) and darker at the bottom.</summary>
    public static Brush TintFace(Brush status, byte topAlpha = 0x33, byte bottomAlpha = 0x12)
    {
        var c = ((SolidColorBrush)status).Color;
        var face = new LinearGradientBrush(Color.FromArgb(topAlpha, c.R, c.G, c.B), Color.FromArgb(bottomAlpha, c.R, c.G, c.B), 90);
        face.Freeze(); return face;
    }

    // ------------------------------------------------------------------ text

    private static TextBlock Styled(string style, string text) { var t = new TextBlock { Text = text }; t.SetResourceReference(FrameworkElement.StyleProperty, style); return t; }
    public static TextBlock PageTitle(string text) => Styled("PageTitle", text);
    public static TextBlock SectionTitle(string text) => Styled("SectionTitle", text);
    public static TextBlock Body(string text) => Styled("BodyText", text);
    public static TextBlock Help(string text) => Styled("HelpText", text);
    public static TextBlock Caption(string text) => Styled("CaptionText", text);
    public static TextBlock Mono(string text) => Styled("MonoText", text);
    /// <summary>A line of text in a status colour (for messages that are not a badge).</summary>
    public static TextBlock StatusText(string text, UiStatus status) { var t = Body(text); t.Foreground = ForStatus(status); return t; }

    // Compact title block shared by the management windows.
    public static DockPanel WorkspaceHeader(string icon, string title, string? subtitle = null)
    {
        var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var tile = new Border {
            Background = BackgroundFor(UiStatus.Accent), CornerRadius = new CornerRadius(10),
            Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,12,0),
            Child = Glyph(icon, 23, AccentText)
        };
        DockPanel.SetDock(tile, Dock.Left);
        row.Children.Add(tile);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = title });
        if (!string.IsNullOrEmpty(subtitle))
            titles.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = Muted,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,2,0,0) });
        row.Children.Add(titles);
        return row;
    }

    public static FluentIcon Glyph(string icon, double size = 16, Brush? color = null)
    {
        var glyph = new FluentIcon { Data = R<Geometry>("Fi." + icon), Size = size, HorizontalAlignment = HorizontalAlignment.Center };
        if (color != null) glyph.Foreground = color;
        return glyph;
    }

    public static StackPanel IconLabel(string icon, string label, double size = 16)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Glyph(icon, size));
        if (label.Length != 0) row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(6,0,0,0), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    public static Button Command(string label, string icon, Action click, string style = "Secondary", bool iconOnly = false)
    {
        var button = Button(label, click);
        button.Content = IconLabel(icon, iconOnly ? "" : label);
        button.SetResourceReference(FrameworkElement.StyleProperty, style);
        button.Padding = new Thickness(iconOnly ? 6 : 9, 4, iconOnly ? 6 : 9, 4);
        if (iconOnly) button.ToolTip = label;
        return button;
    }

    // ------------------------------------------------------------------ surfaces

    public static Border Card(UIElement child, Thickness? margin = null)
    {
        var b = new Border { Child = child, Margin = margin ?? new Thickness(0, 0, 0, 12) };
        b.SetResourceReference(FrameworkElement.StyleProperty, "Card");
        return b;
    }
    public static Border Inset(UIElement child) { var b = new Border { Child = child }; b.SetResourceReference(FrameworkElement.StyleProperty, "Inset"); return b; }

    /// <summary>A status badge: the word says the state; colour only supports it.</summary>
    public static Border Badge(string text, UiStatus status)
    {
        var b = new Border { Child = new TextBlock { Text = text, FontSize = 11, Foreground = ForStatus(status) }, Background = BackgroundFor(status), BorderBrush = ForStatus(status) };
        b.SetResourceReference(FrameworkElement.StyleProperty, "Badge");
        b.BorderBrush = new SolidColorBrush(((SolidColorBrush)ForStatus(status)).Color) { Opacity = 0.45 };
        return b;
    }

    /// <summary>A banner for warnings and errors that must stay visible (icon-free, text first).</summary>
    public static Border Banner(string text, UiStatus status, UIElement? action = null)
    {
        var row = new DockPanel();
        if (action != null) { DockPanel.SetDock(action, Dock.Right); row.Children.Add(action); }
        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ForStatus(status), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        return new Border { Child = row, Background = BannerFor(status), BorderBrush = new SolidColorBrush(((SolidColorBrush)ForStatus(status)).Color) { Opacity = 0.5 }, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) };
    }

    // ------------------------------------------------------------------ commands

    /// <summary>primary, secondary, small, tertiary, danger, link, tool, icon.</summary>
    public static Button Button(string text, Action click, string kind = "secondary", string? tooltip = null)
    {
        var style = kind switch { "primary" => "Primary", "small" => "Small", "smallPrimary" => "SmallPrimary", "tertiary" => "Subtle", "danger" => "Danger", "link" => "Link", "tool" => "Tool", "icon" => "IconButton", _ => "Secondary" };
        var b = new Button { Content = text, ToolTip = tooltip, Margin = new Thickness(0, 0, 8, 0) };
        b.SetResourceReference(FrameworkElement.StyleProperty, style);
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    public static StackPanel ActionRow(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }
}
