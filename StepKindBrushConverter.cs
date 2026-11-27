using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>
/// The colour family of a step kind, for the icon tile in the steps list: navigation is sky blue, pointer actions violet,
/// typing and choosing teal, waits amber, checks and data green, AI rose and logic/API orange. ConverterParameter picks the
/// part: "fg" (the icon), "tile" (the tile's face: a soft gradient of the colour) or "edge" (the tile's fine border).
/// Brushes are frozen and cached, so a long list costs nothing extra.
/// </summary>
public sealed class StepKindBrushConverter : IValueConverter
{
    private static readonly Color Navigation = Color.FromRgb(0x5E, 0xB4, 0xFF), Pointer = Color.FromRgb(0xA8, 0x8C, 0xFF),
        Input = Color.FromRgb(0x3F, 0xD4, 0xB8), Wait = Color.FromRgb(0xF2, 0xBB, 0x5C), Data = Color.FromRgb(0x72, 0xD9, 0x8F),
        Ai = Color.FromRgb(0xEE, 0x8C, 0xE6), Logic = Color.FromRgb(0xFF, 0x9F, 0x6E), Other = Color.FromRgb(0x96, 0xB4, 0xE8);

    private static Color Family(string? kind) => kind switch
    {
        "navigate" or "back" or "reload" or "waitUrl" or "newTab" or "switchTab" or "closeTab" or "expectPopup" or "waitPopup" => Navigation,
        "click" or "doubleClick" or "rightClick" or "move" or "scroll" or "drag" => Pointer,
        "fill" or "type" or "select" or "check" or "uncheck" or "key" or "upload" => Input,
        "wait" or "waitFor" or "waitHidden" or "waitText" or "waitDownload" or "manual" => Wait,
        "assertText" or "extract" or "screenshot" or "download" or "downloadFile" or "dataFetch" or "changeDetect" => Data,
        "agent" or "aiAgent" => Ai,
        "condition" or "setVariable" or "apiRequest" or "dialog" => Logic,
        _ => Other,
    };

    private static readonly Dictionary<(Color, string), Brush> Cache = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var color = Family(value as string);
        var part = parameter as string ?? "fg";
        lock (Cache)
        {
            if (Cache.TryGetValue((color, part), out var cached)) return cached;
            Brush brush = part switch
            {
                "tile" => new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(0x30, color.R, color.G, color.B), 0),
                    new(Color.FromArgb(0x12, color.R, color.G, color.B), 1),
                }, new System.Windows.Point(0, 0), new System.Windows.Point(1, 1)),
                "edge" => new SolidColorBrush(Color.FromArgb(0x3C, color.R, color.G, color.B)),
                _ => new SolidColorBrush(color),
            };
            brush.Freeze();
            return Cache[(color, part)] = brush;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
