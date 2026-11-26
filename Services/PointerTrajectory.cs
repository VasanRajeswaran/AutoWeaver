using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>A cursor position and its deadline, measured from the start of a movement.</summary>
public sealed record PointerSample(double X, double Y, int TimeMs);

/// <summary>A run's movement habit: how strongly paths curve, the side they favour (0: either), and the sample spacing.</summary>
public sealed record PointerStyle(double Curvature, int Side, int SampleMinMs, int SampleMaxMs);

/// <summary>Builds a continuous, time-based gesture without depending on browser or Windows APIs.</summary>
public static class PointerTrajectory
{
    /// <summary>Fresh bounded cubic gesture for playback; exact endpoints are retained.</summary>
    public static IReadOnlyList<PointerSample> BuildRandomized(double startX, double startY, double targetX, double targetY,
        double speed, Random? random = null, PointerStyle? style = null)
    {
        if (!double.IsFinite(startX) || !double.IsFinite(startY) || !double.IsFinite(targetX) || !double.IsFinite(targetY))
            throw new ArgumentException("Cursor coordinates must be finite.");
        if (!double.IsFinite(speed) || speed <= 0) throw new ArgumentOutOfRangeException(nameof(speed));
        random ??= Random.Shared;
        var start = new Point(startX, startY); var end = new Point(targetX, targetY);
        var distance = Distance(start, end);
        if (!double.IsFinite(distance)) throw new ArgumentException("Cursor coordinates exceed the supported range.");
        if (distance == 0) return [new(startX, startY, 0), new(targetX, targetY, 160)];
        // Bend: either side by default; a style favours one side (occasionally the other) and scales the curve.
        var side = style is { Side: not 0 } ? style.Side * (random.NextDouble() < .25 ? -1 : 1) * (.25 + random.NextDouble() * .75) : random.NextDouble() * 2 - 1;
        var bend = Math.Min(90 * (style?.Curvature ?? 1), distance * .18 * Math.Clamp(style?.Curvature ?? 1, .1, 3)) * side;
        int sampleMin = Math.Clamp(style?.SampleMinMs ?? 8, 4, 40), sampleMax = Math.Clamp(style?.SampleMaxMs ?? 20, sampleMin, 60);
        var nx = distance > .001 ? -(targetY - startY) / distance : 0;
        var ny = distance > .001 ? (targetX - startX) / distance : 0;
        Point Control(double t, double offset)
        {
            var point = Lerp(start, end, t);
            return new(Math.Max(0, point.X + nx * offset), Math.Max(0, point.Y + ny * offset));
        }
        var c1 = Control(.18 + random.NextDouble() * .22, bend);
        var c2 = Control(.6 + random.NextDouble() * .22, bend * (.35 + random.NextDouble()));
        var duration = (int)Math.Clamp((250 + distance * .55) * (.7 + random.NextDouble() * .7) / Math.Clamp(speed, .1, 10), 160, 18000);
        var result = new List<PointerSample> { new(startX, startY, 0) };
        for (var time = random.Next(sampleMin, sampleMax + 1); time < duration; time += random.Next(sampleMin, sampleMax + 1))
        {
            var t = (double)time / duration;
            t = t * t * (3 - 2 * t);
            var p = Lerp(Lerp(Lerp(start, c1, t), Lerp(c1, c2, t), t), Lerp(Lerp(c1, c2, t), Lerp(c2, end, t), t), t);
            result.Add(new(p.X, p.Y, time));
        }
        result.Add(new(targetX, targetY, duration));
        return result;
    }

    // Explicit wait steps bypass this: their requested duration remains a contract.
    public static int BeforeActionDelay(int recordedMs) =>
        (int)Math.Clamp(recordedMs * (.75 + Random.Shared.NextDouble() * .6) + Random.Shared.Next(40, 241), 0, 3600000);

    public static IReadOnlyList<PointerSample> Build(
        double startX, double startY, double targetX, double targetY,
        List<PointerPoint>? path, double recordedX, double recordedY, double speed)
    {
        if (!double.IsFinite(startX) || !double.IsFinite(startY) || !double.IsFinite(targetX) || !double.IsFinite(targetY))
            throw new ArgumentException("Cursor coordinates must be finite.");
        if (!double.IsFinite(speed) || speed <= 0) throw new ArgumentOutOfRangeException(nameof(speed), "Pointer speed must be positive and finite.");

        var start = new Point(startX, startY);
        var target = new Point(targetX, targetY);
        var recorded = path?.Where(point => point != null && double.IsFinite(point.X) && double.IsFinite(point.Y)).ToArray() ?? [];
        if (recorded.Length > 1 && recorded[^1].T - recorded[0].T > 0)
            return FollowRecorded(start, target, recorded, speed);

        var points = new List<Point> { start };
        if (recorded.Length == 1 && double.IsFinite(recordedX) && double.IsFinite(recordedY))
        {
            var single = new Point(recorded[0].X + targetX - recordedX, recorded[0].Y + targetY - recordedY);
            if (double.IsFinite(single.X) && double.IsFinite(single.Y) && Distance(start, single) >= 1.5) points.Add(single);
        }
        var recordedDuration = 0d;
        // Always end at the resolved target, even if the final recorded point was some distance away.
        if (points.Count == 1 || Distance(points[^1], target) > .001) points.Add(target);
        else points[^1] = target;

        // Two rounds of corner cutting soften bends using convex interpolation only: no spline overshoot.
        for (var pass = 0; pass < 2 && points.Count > 2; pass++)
        {
            var rounded = new List<Point>(points.Count * 2) { start };
            for (var i = 0; i < points.Count - 1; i++)
            {
                rounded.Add(Lerp(points[i], points[i + 1], .25));
                rounded.Add(Lerp(points[i], points[i + 1], .75));
            }
            rounded.Add(target);
            points = rounded;
        }

        var lengths = new double[points.Count];
        for (var i = 1; i < points.Count; i++) lengths[i] = lengths[i - 1] + Distance(points[i - 1], points[i]);
        var totalLength = lengths[^1];
        if (!double.IsFinite(totalLength)) throw new ArgumentException("Cursor coordinates exceed the supported range.");
        var naturalDuration = Math.Clamp(Math.Max(250 + totalLength * .55, recordedDuration), 250, 1800);
        // The minimum keeps fast replay visibly continuous, while a low speed deliberately takes longer.
        var duration = (int)Math.Clamp(Math.Round(naturalDuration / Math.Clamp(speed, .1, 10)), 160, 18000);
        var intervals = Math.Max(1, (int)Math.Ceiling(duration / 12d));
        var result = new List<PointerSample>(intervals + 1) { new(startX, startY, 0) };
        var segment = 1;
        for (var i = 1; i < intervals; i++)
        {
            var progress = (double)i / intervals;
            var eased = progress * progress * (3 - 2 * progress);
            var distance = eased * totalLength;
            while (segment < points.Count - 1 && lengths[segment] < distance) segment++;
            var segmentLength = lengths[segment] - lengths[segment - 1];
            var local = segmentLength < .000001 ? 1 : Math.Clamp((distance - lengths[segment - 1]) / segmentLength, 0, 1);
            var point = Lerp(points[segment - 1], points[segment], local);
            result.Add(new PointerSample(point.X, point.Y, (int)Math.Round(progress * duration)));
        }
        result.Add(new PointerSample(targetX, targetY, duration));
        return result;
    }

    /// <summary>Longest pause kept between two recorded samples; a resting hand does not need replaying in full.</summary>
    private const double MaximumIdleGapMs = 250;
    /// <summary>Longest recorded movement replayed at 1× after idle pauses are shortened.</summary>
    private const double MaximumRecordedMs = 10000;

    /// <summary>
    /// Replays the recorded movement with its own shape and timing. Rather than shifting the whole path
    /// (which forced a detour from the real cursor to the path's old start), the path is anchored at both
    /// ends: the correction blends from the actual start position to the resolved target along its length.
    /// </summary>
    private static IReadOnlyList<PointerSample> FollowRecorded(Point start, Point target, PointerPoint[] recorded, double speed)
    {
        var points = new Point[recorded.Length];
        var times = new double[recorded.Length];
        var lengths = new double[recorded.Length];
        for (var i = 0; i < recorded.Length; i++)
        {
            points[i] = new Point(recorded[i].X, recorded[i].Y);
            if (i == 0) continue;
            times[i] = times[i - 1] + Math.Clamp((double)recorded[i].T - recorded[i - 1].T, 0, MaximumIdleGapMs);
            lengths[i] = lengths[i - 1] + Distance(points[i - 1], points[i]);
        }
        var startShift = new Point(start.X - points[0].X, start.Y - points[0].Y);
        var endShift = new Point(target.X - points[^1].X, target.Y - points[^1].Y);
        var total = lengths[^1];
        for (var i = 0; i < points.Length; i++)
        {
            var share = total > .001 ? lengths[i] / total : (double)i / (points.Length - 1);
            points[i] = new Point(points[i].X + startShift.X * (1 - share) + endShift.X * share, points[i].Y + startShift.Y * (1 - share) + endShift.Y * share);
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y)) throw new ArgumentException("Cursor coordinates exceed the supported range.");
        }
        var span = Math.Min(times[^1], MaximumRecordedMs);
        var duration = (int)Math.Clamp(Math.Round(span / Math.Clamp(speed, .1, 10)), 160, 18000);
        var intervals = Math.Max(1, (int)Math.Ceiling(duration / 12d));
        var result = new List<PointerSample>(intervals + 1) { new(start.X, start.Y, 0) };
        var segment = 1;
        for (var i = 1; i < intervals; i++)
        {
            var progress = (double)i / intervals;
            var at = progress * times[^1];
            while (segment < points.Length - 1 && times[segment] < at) segment++;
            var gap = times[segment] - times[segment - 1];
            var local = gap < .000001 ? 1 : Math.Clamp((at - times[segment - 1]) / gap, 0, 1);
            var point = Lerp(points[segment - 1], points[segment], local);
            result.Add(new PointerSample(point.X, point.Y, (int)Math.Round(progress * duration)));
        }
        result.Add(new PointerSample(target.X, target.Y, duration));
        return result;
    }

    private readonly record struct Point(double X, double Y);
    private static Point Lerp(Point a, Point b, double t) => new(a.X * (1 - t) + b.X * t, a.Y * (1 - t) + b.Y * t);
    private static double Distance(Point a, Point b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
}
