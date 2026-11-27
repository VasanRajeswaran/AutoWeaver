using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AutoWeaver;

/// <summary>
/// Draws one Fluent UI System Icon (a frozen 20×20 geometry from Icons.xaml) at any size.
/// It inherits the text colour like a font glyph, so hover, disabled and accent states keep
/// working, and it costs a single geometry draw: no font, no layout children.
/// </summary>
public sealed class FluentIcon : FrameworkElement
{
    private const double Grid = 20;

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(FluentIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(FluentIcon),
        new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((FluentIcon)d).UpdateSpin()));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(FluentIcon),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>A slow, continuous rotation for "working" states. Only runs while true.</summary>
    public static readonly DependencyProperty IsSpinningProperty = DependencyProperty.Register(nameof(IsSpinning), typeof(bool), typeof(FluentIcon),
        new FrameworkPropertyMetadata(false, (d, _) => ((FluentIcon)d).UpdateSpin()));

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public bool IsSpinning { get => (bool)GetValue(IsSpinningProperty); set => SetValue(IsSpinningProperty, value); }

    private static readonly Dictionary<double, Transform> Scales = new();

    public FluentIcon()
    {
        SnapsToDevicePixels = true;
        VerticalAlignment = VerticalAlignment.Center;
        Focusable = false;
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext context)
    {
        if (Data is not { } data) return;
        if (!Scales.TryGetValue(Size, out var scale))
        {
            scale = new ScaleTransform(Size / Grid, Size / Grid);
            scale.Freeze();
            Scales[Size] = scale;
        }
        context.PushTransform(scale);
        context.DrawGeometry(Foreground, null, data);
        context.Pop();
    }

    private void UpdateSpin()
    {
        if (!IsSpinning)
        {
            if (RenderTransform is RotateTransform stopped) stopped.BeginAnimation(RotateTransform.AngleProperty, null);
            RenderTransform = Transform.Identity;
            return;
        }
        var rotate = new RotateTransform(0, Size / 2, Size / 2);
        var turn = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(turn, 30);
        RenderTransform = rotate;
        rotate.BeginAnimation(RotateTransform.AngleProperty, turn);
    }
}

/// <summary>One-attribute menu icons: ui:MenuIcon.Name="save_20_regular" sets the item's Icon.</summary>
public static class MenuIcon
{
    public static readonly DependencyProperty NameProperty = DependencyProperty.RegisterAttached("Name", typeof(string), typeof(MenuIcon),
        new PropertyMetadata(null, (d, e) =>
        {
            if (d is not System.Windows.Controls.MenuItem item) return;
            item.Icon = e.NewValue is string name && Application.Current?.TryFindResource("Fi." + name) is Geometry data
                ? new FluentIcon { Data = data, Size = 16 } : null;
        }));
    public static string? GetName(DependencyObject element) => (string?)element.GetValue(NameProperty);
    public static void SetName(DependencyObject element, string? value) => element.SetValue(NameProperty, value);
}

/// <summary>Maps a workflow step's Kind to its Fluent icon in Icons.xaml.</summary>
public sealed class StepIconConverter : IValueConverter
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["navigate"] = "globe_20_regular", ["click"] = "cursor_click_20_regular", ["doubleClick"] = "cursor_click_20_regular",
        ["rightClick"] = "cursor_20_regular", ["fill"] = "textbox_20_regular", ["type"] = "text_t_20_regular",
        ["select"] = "text_bullet_list_ltr_20_regular", ["check"] = "checkbox_checked_20_regular", ["uncheck"] = "checkbox_unchecked_20_regular",
        ["key"] = "keyboard_20_regular", ["move"] = "cursor_hover_20_regular", ["scroll"] = "arrow_autofit_height_20_regular",
        ["back"] = "arrow_left_20_regular", ["reload"] = "arrow_clockwise_20_regular", ["wait"] = "timer_20_regular",
        ["waitFor"] = "eye_20_regular", ["waitHidden"] = "eye_off_20_regular", ["waitText"] = "text_quote_20_regular",
        ["waitUrl"] = "link_20_regular", ["assertText"] = "checkmark_circle_20_regular", ["extract"] = "clipboard_text_ltr_20_regular",
        ["screenshot"] = "camera_20_regular", ["manual"] = "hand_left_20_regular", ["newTab"] = "tab_add_20_regular",
        ["switchTab"] = "tabs_20_regular", ["closeTab"] = "dismiss_square_20_regular", ["expectPopup"] = "window_new_20_regular",
        ["waitPopup"] = "window_new_20_regular", ["upload"] = "arrow_upload_20_regular", ["download"] = "arrow_download_20_regular",
        ["waitDownload"] = "arrow_download_20_regular", ["dialog"] = "chat_bubbles_question_20_regular", ["agent"] = "sparkle_20_regular",
        ["aiAgent"] = "sparkle_20_regular", ["apiRequest"] = "link_20_regular", ["setVariable"] = "braces_variable_20_regular", ["condition"] = "arrow_shuffle_20_regular",
        ["dataFetch"] = "clipboard_text_ltr_20_regular", ["changeDetect"] = "eye_20_regular", ["downloadFile"] = "arrow_download_20_regular", ["drag"] = "hand_left_20_regular",
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Application.Current?.TryFindResource("Fi." + (value is string kind && Names.TryGetValue(kind, out var name) ? name : "cursor_20_regular"));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
