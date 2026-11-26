using System.Globalization;
using System.Windows;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The coming days as 24-hour bars, one lane per workflow. A translucent band is the window in which a
/// day's random runs will fall; a solid mark is a known run time, as wide as the time that run reserves.
/// Drawn directly (no child elements), so it stays cheap however many runs there are.
/// </summary>
public sealed class WeekTimeline : FrameworkElement
{
    private const double LabelWidth = 76, HeaderHeight = 18, LaneHeight = 9, LaneGap = 3, RowPadding = 6, RightPadding = 10;
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x6C, 0xB4, 0xF5), Color.FromRgb(0x7E, 0xD8, 0xC0), Color.FromRgb(0xF0, 0xC9, 0x8A), Color.FromRgb(0xFF, 0x9B, 0xC2),
        Color.FromRgb(0xA9, 0x9B, 0xFF), Color.FromRgb(0x9F, 0xE0, 0x8A), Color.FromRgb(0xFF, 0xB8, 0x6B), Color.FromRgb(0xD6, 0xA8, 0xFF)
    ];
    private static readonly Brush Track = Frozen(Color.FromRgb(0x1B, 0x1D, 0x25)), Grid = Frozen(Color.FromRgb(0x2A, 0x2D, 0x39)),
        Muted = Frozen(Color.FromRgb(0x9C, 0xA3, 0xB7)), Text = Frozen(Color.FromRgb(0xE6, 0xE8, 0xF0)), Failed = Frozen(Color.FromRgb(0xF0, 0x80, 0x80));
    private static readonly Pen NowPen = FrozenPen(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), 1), GridPen = FrozenPen(Color.FromRgb(0x2A, 0x2D, 0x39), 1),
        RunningPen = FrozenPen(Colors.White, 1.5);
    private static readonly Typeface Face = new("Segoe UI");

    private IReadOnlyList<ForecastDay> _days = [];
    private IReadOnlyList<string> _order = [];
    private DateOnly _from;
    private int _count = 7;
    private TimeZoneInfo _zone = TimeZoneInfo.Local;
    private DateTimeOffset? _now;
    private string? _dimOthersThan;

    private static SolidColorBrush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    private static Pen FrozenPen(Color color, double thickness) { var pen = new Pen(Frozen(color), thickness); pen.Freeze(); return pen; }

    /// <summary>A stable colour per workflow: its position in the given order picks from the palette.</summary>
    public static Color ColorFor(IReadOnlyList<string> order, string workflowId)
    {
        var index = -1;
        for (var i = 0; i < order.Count; i++) if (string.Equals(order[i], workflowId, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
        return Palette[(index < 0 ? 0 : index) % Palette.Length];
    }

    /// <param name="order">Workflow IDs in display order; it fixes each workflow's lane and colour.</param>
    /// <param name="dimOthersThan">When set, every other workflow is drawn faintly, so this one stands out.</param>
    public void Show(IReadOnlyList<ForecastDay> days, IReadOnlyList<string> order, DateOnly from, int count, TimeZoneInfo zone, DateTimeOffset? now, string? dimOthersThan = null)
    {
        _days = days; _order = order; _from = from; _count = Math.Max(1, count); _zone = zone; _now = now; _dimOthersThan = dimOthersThan;
        InvalidateMeasure(); InvalidateVisual();
    }

    private int Lanes => Math.Max(1, _order.Count);
    private double RowHeight => RowPadding * 2 + Lanes * LaneHeight + (Lanes - 1) * LaneGap;

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 520 : Math.Max(260, available.Width), HeaderHeight + _count * (RowHeight + 4));

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Label(string text, Brush brush, double size = 11, bool bold = false) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bold ? new Typeface(Face.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal) : Face, size, brush, dpi);
        double left = LabelWidth, width = Math.Max(40, ActualWidth - LabelWidth - RightPadding);
        double X(double hours) => left + width * Math.Clamp(hours, 0, 24) / 24;
        for (var hour = 0; hour <= 24; hour += 6)
        {
            var label = Label(hour.ToString("00", CultureInfo.InvariantCulture), Muted, 10);
            dc.DrawText(label, new Point(Math.Min(X(hour) - label.Width / 2, ActualWidth - label.Width), 1));
        }
        var today = _now is { } instant ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _zone).DateTime) : (DateOnly?)null;
        for (var row = 0; row < _count; row++)
        {
            var date = _from.AddDays(row);
            var top = HeaderHeight + row * (RowHeight + 4);
            var isToday = date == today;
            dc.DrawText(Label(isToday ? "Today" : date.ToString("ddd d", CultureInfo.InvariantCulture), isToday ? Text : Muted, 11, isToday), new Point(2, top + RowHeight / 2 - 8));
            dc.DrawRoundedRectangle(Track, null, new Rect(left, top, width, RowHeight), 5, 5);
            for (var hour = 6; hour < 24; hour += 6) dc.DrawLine(GridPen, new Point(X(hour), top + 2), new Point(X(hour), top + RowHeight - 2));
            foreach (var day in _days)
            {
                if (day.Date != date) continue;
                var lane = 0;
                for (var i = 0; i < _order.Count; i++) if (string.Equals(_order[i], day.Schedule.WorkflowId, StringComparison.OrdinalIgnoreCase)) { lane = i; break; }
                var y = top + RowPadding + lane * (LaneHeight + LaneGap);
                var color = ColorFor(_order, day.Schedule.WorkflowId);
                var dim = _dimOthersThan != null && !string.Equals(_dimOthersThan, day.Schedule.WorkflowId, StringComparison.OrdinalIgnoreCase);
                byte Alpha(double strength) => (byte)(255 * strength * (dim ? .35 : 1));
                if (day.Rule is { Mode: "random" } rule && TimeOnly.TryParseExact(rule.StartTime, "HH:mm", out var start) && TimeOnly.TryParseExact(rule.EndTime, "HH:mm", out var end))
                {
                    var band = new Rect(X(start.ToTimeSpan().TotalHours), y, Math.Max(2, X(end.ToTimeSpan().TotalHours) - X(start.ToTimeSpan().TotalHours)), LaneHeight);
                    dc.DrawRoundedRectangle(Frozen(Color.FromArgb(Alpha(day.Exact ? .16 : .30), color.R, color.G, color.B)), null, band, 3, 3);
                }
                var reserve = ScheduleConflicts.ReserveOf(day.Schedule) / 60.0;
                foreach (var run in day.Runs)
                {
                    var local = TimeZoneInfo.ConvertTime(run.At, _zone);
                    if (DateOnly.FromDateTime(local.DateTime) != date) continue;
                    var hours = local.TimeOfDay.TotalHours;
                    var mark = new Rect(X(hours), y, Math.Max(3, X(hours + reserve) - X(hours)), LaneHeight);
                    var brush = run.Status switch
                    {
                        ScheduledRunStatus.Failed or ScheduledRunStatus.Missed or ScheduledRunStatus.Interrupted or ScheduledRunStatus.Cancelled => dim ? Frozen(Color.FromArgb(Alpha(1), 0xF0, 0x80, 0x80)) : Failed,
                        ScheduledRunStatus.Succeeded => Frozen(Color.FromArgb(Alpha(.5), color.R, color.G, color.B)),
                        _ => Frozen(Color.FromArgb(Alpha(1), color.R, color.G, color.B))
                    };
                    dc.DrawRoundedRectangle(brush, run.Status == ScheduledRunStatus.Running ? RunningPen : null, mark, 2, 2);
                }
            }
            if (isToday && _now is { } now)
            {
                var x = X(TimeZoneInfo.ConvertTime(now, _zone).TimeOfDay.TotalHours);
                dc.DrawLine(NowPen, new Point(x, top - 1), new Point(x, top + RowHeight + 1));
            }
        }
    }
}
