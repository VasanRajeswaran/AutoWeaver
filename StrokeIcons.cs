using System.Windows;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>
/// A few icons the Fluent set in Icons.xaml lacks, drawn as simple line paths on the same 20×20 grid and widened
/// once at start-up into frozen outline geometry, so FluentIcon draws them exactly like the others (one fill).
/// </summary>
public static class StrokeIcons
{
    private static readonly (string Name, string Path)[] Lines =
    [
        ("edit_20_regular", "M 13.2 3.9 A 1.8 1.8 0 0 1 15.75 3.9 L 16.1 4.25 A 1.8 1.8 0 0 1 16.1 6.8 L 7.4 15.5 L 3.6 16.4 L 4.5 12.6 Z M 11.6 5.5 L 14.5 8.4"),
        ("clock_20_regular", "M 3 10 A 7 7 0 1 1 17 10 A 7 7 0 1 1 3 10 Z M 10 6.2 V 10 L 12.6 11.6"),
        ("power_20_regular", "M 10 3.2 V 9.6 M 6.4 5.4 A 6.2 6.2 0 1 0 13.6 5.4"),
        ("calendar_add_20_regular", "M 5.5 4.5 H 14.5 A 2 2 0 0 1 16.5 6.5 V 14.5 A 2 2 0 0 1 14.5 16.5 H 5.5 A 2 2 0 0 1 3.5 14.5 V 6.5 A 2 2 0 0 1 5.5 4.5 Z M 3.5 8 H 16.5 M 7 3 V 5.5 M 13 3 V 5.5 M 10 10 V 14.2 M 7.9 12.1 H 12.1"),
        ("server_20_regular", "M 5 3.5 H 15 A 1.5 1.5 0 0 1 16.5 5 V 8 A 1.5 1.5 0 0 1 15 9.5 H 5 A 1.5 1.5 0 0 1 3.5 8 V 5 A 1.5 1.5 0 0 1 5 3.5 Z M 5 10.5 H 15 A 1.5 1.5 0 0 1 16.5 12 V 15 A 1.5 1.5 0 0 1 15 16.5 H 5 A 1.5 1.5 0 0 1 3.5 15 V 12 A 1.5 1.5 0 0 1 5 10.5 Z M 6.5 6.5 H 6.6 M 6.5 13.5 H 6.6"),
    ];

    public static void Register(ResourceDictionary resources)
    {
        var pen = new Pen(Brushes.Black, 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        foreach (var (name, path) in Lines)
        {
            var key = "Fi." + name;
            if (resources.Contains(key)) continue;
            var outline = Geometry.Parse(path).GetWidenedPathGeometry(pen, 0.02, ToleranceType.Absolute);
            outline.Freeze();
            resources[key] = outline;
        }
    }
}
