using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>Softens a color without dimming the row's text, icons, or other children.</summary>
public sealed class HalfOpacityBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text)) return Brushes.Transparent;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text)) { Opacity = 0.5 };
        brush.Freeze();
        return brush;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
