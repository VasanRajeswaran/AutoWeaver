using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace AutoWeaver;

/// <summary>
/// Draws the AutoWeaver logo on, the way a pen writes the W: from the top left down to the floor, up to the middle peak,
/// down to the floor again and up to the top right. The logo is revealed through a mask, a thick round pen tracing the W's
/// centre line, so the real artwork appears stroke by stroke rather than fading in. As the pen lifts, the logo settles
/// to full size. Played when the Studio's placeholder appears (start-up, and each time a run ends and the browser is
/// released) and in About, where a soft glow follows as the pen lifts. Skipped when Windows' animation effects are off.
/// </summary>
internal static class LogoAnimation
{
    // The W's centre line in the logo's own 256 × 256 square (Assets/AutoWeaver.png): top left, floor, peak, floor, top right.
    private static readonly Point[] Pen = [new(40, 36), new(86, 212), new(128, 100), new(170, 212), new(216, 36)];
    private const double PenWidth = 64;   // wider than a stroke of the W, so each stroke is revealed whole
    private static readonly TimeSpan DrawTime = TimeSpan.FromMilliseconds(1600), SettleTime = TimeSpan.FromMilliseconds(900);

    /// <summary>Plays the draw-on animation on <paramref name="logo"/> (once it is on screen); <paramref name="glow"/> adds a
    /// soft glow that comes and goes when the drawing is complete (About only; the browser's logo stays plain).</summary>
    public static void Play(Image logo, bool glow = false)
    {
        if (logo.Source == null || logo.Visibility != Visibility.Visible) return;
        if (!SystemParameters.ClientAreaAnimation) { logo.Opacity = 1; return; }   // animations off: simply shown
        if (!logo.IsLoaded) { RoutedEventHandler? once = null; once = (_, _) => { logo.Loaded -= once; Play(logo, glow); }; logo.Loaded += once; return; }
        logo.Effect = null;

        // The pen: one dash as long as the whole W, starting just beyond its start, moved along until it covers it all.
        // (A stroke's dash lengths are in multiples of its thickness.)
        var length = 0.0;
        for (var i = 1; i < Pen.Length; i++) length += (Pen[i] - Pen[i - 1]).Length;
        var dash = (length + PenWidth) / PenWidth;
        var figure = new PathFigure { StartPoint = Pen[0], IsFilled = false };
        figure.Segments.Add(new PolyLineSegment(Pen.Skip(1), true) { IsSmoothJoin = true });
        var pen = new Path
        {
            Data = new PathGeometry([figure]), Stroke = Brushes.White, StrokeThickness = PenWidth,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, StrokeDashCap = PenLineCap.Round,
            // The gap after the dash is longer than the whole W, so the next dash's round cap never shows at the far end
            // (with an equal gap it appeared as a dot at the top right just before the drawing began).
            StrokeDashArray = [dash, dash + 4], StrokeDashOffset = dash + 1,
        };
        var canvas = new Canvas { Width = 256, Height = 256, Background = Brushes.Transparent, Children = { pen } };
        canvas.Measure(new Size(256, 256)); canvas.Arrange(new Rect(0, 0, 256, 256));
        var mask = new VisualBrush(canvas) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 256, 256) };
        logo.OpacityMask = mask;
        logo.Opacity = 1;   // the logo is kept hidden until now, so it never flashes as a static image before drawing

        // While it draws, the logo grows very slightly into place; in About, a soft glow comes and goes when the pen lifts.
        var scale = new ScaleTransform(0.94, 0.94);
        logo.RenderTransformOrigin = new Point(0.5, 0.5);
        logo.RenderTransform = scale;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };   // starts promptly, glides, lands softly
        var grow = new DoubleAnimation(0.94, 1, DrawTime) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);

        var draw = new DoubleAnimation(dash + 1, 0, DrawTime) { EasingFunction = ease };
        draw.Completed += (_, _) =>
        {
            if (!ReferenceEquals(logo.OpacityMask, mask)) return;   // replayed meanwhile: the newer drawing owns the logo
            logo.OpacityMask = null;
            if (!glow) return;
            var halo = new DropShadowEffect { Color = Color.FromRgb(0x3F, 0xB0, 0xF5), ShadowDepth = 0, BlurRadius = 0, Opacity = 0.75 };
            logo.Effect = halo;
            var bloom = new DoubleAnimationUsingKeyFrames { Duration = SettleTime };
            bloom.KeyFrames.Add(new EasingDoubleKeyFrame(30, KeyTime.FromPercent(0.35), new SineEase { EasingMode = EasingMode.EaseOut }));
            bloom.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), new SineEase { EasingMode = EasingMode.EaseInOut }));
            bloom.Completed += (_, _) => { if (ReferenceEquals(logo.Effect, halo)) logo.Effect = null; };
            halo.BeginAnimation(DropShadowEffect.BlurRadiusProperty, bloom);
        };
        pen.BeginAnimation(Shape.StrokeDashOffsetProperty, draw);
    }
}
