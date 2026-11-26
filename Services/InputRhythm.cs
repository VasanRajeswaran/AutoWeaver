using System.Globalization;

namespace AutoWeaver.Services;

/// <summary>
/// The input style of one run. A fresh one is drawn for every run, repetition and retry, so no two runs move
/// the mouse, scroll or type alike: each has its own pointer pace and curve habit, aim spread, typing speed,
/// rhythm and pauses, scroll step and pace. Within a run the style stays consistent, like one person's habits,
/// and every individual movement, keystroke and wheel notch still varies. The workflow itself (what is
/// clicked, typed and where it scrolls to) is never changed.
/// </summary>
public sealed class InputRhythm
{
    private readonly Random _random;
    private int _burstLeft;

    // Pointer
    public double PointerPace { get; }
    public double Curvature { get; }
    public int CurveSide { get; }
    public int SampleMinMs { get; }
    public int SampleMaxMs { get; }
    public double AimSpread { get; }
    public int PressMinMs { get; }
    public int PressMaxMs { get; }
    // Typing
    public double KeyMeanMs { get; }
    public double KeyJitter { get; }
    public double WordPauseMs { get; }
    public double PunctuationPauseMs { get; }
    public double BurstChance { get; }
    public double HesitationChance { get; }
    // Scrolling
    public int WheelStepMin { get; }
    public int WheelStepMax { get; }
    public double WheelShare { get; }
    public int WheelPauseMinMs { get; }
    public int WheelPauseMaxMs { get; }
    public double ReadingPauseChance { get; }
    /// <summary>Within this many pixels of the destination, the scroll slows down (eases in) instead of stopping dead.</summary>
    public int ApproachDistance { get; }
    /// <summary>How much longer the pauses get right at the destination (1 = no slow-down).</summary>
    public double ApproachSlowdown { get; }
    // Pre-action thinking time
    public double ThinkPace { get; }

    /// <param name="random">Tests pass a seeded generator; runs use a freshly seeded one.</param>
    public InputRhythm(Random? random = null)
    {
        _random = random ?? new Random();
        PointerPace = Range(.72, 1.38);
        Curvature = Range(.35, 1.7);
        CurveSide = _random.Next(3) - 1; // -1 / 1: a habitual side to curve towards; 0: either side
        SampleMinMs = _random.Next(6, 12);
        SampleMaxMs = SampleMinMs + _random.Next(5, 15);
        AimSpread = Range(.08, .34);
        PressMinMs = _random.Next(28, 75);
        PressMaxMs = PressMinMs + _random.Next(30, 95);
        KeyMeanMs = Range(48, 175);
        KeyJitter = Range(.2, .62);
        WordPauseMs = Range(25, 240);
        PunctuationPauseMs = Range(60, 340);
        BurstChance = Range(.03, .14);
        HesitationChance = Range(.005, .045);
        WheelStepMin = _random.Next(18, 62);
        WheelStepMax = WheelStepMin + _random.Next(18, 80);
        WheelShare = Range(.08, .3);
        WheelPauseMinMs = _random.Next(9, 32);
        WheelPauseMaxMs = WheelPauseMinMs + _random.Next(10, 55);
        ReadingPauseChance = Range(.02, .09);
        ApproachDistance = _random.Next(120, 321);
        ApproachSlowdown = Range(1.4, 2.6);
        ThinkPace = Range(.8, 1.3);
    }

    private double Range(double min, double max) => min + _random.NextDouble() * (max - min);
    private int Between(int min, int max) => max <= min ? min : _random.Next(min, max + 1);

    /// <summary>A standard normal draw (Box–Muller).</summary>
    private double Gaussian()
    {
        var u = 1 - _random.NextDouble(); var v = _random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
    }

    /// <summary>A movement path from start to target in this run's style; both endpoints are exact.</summary>
    public IReadOnlyList<PointerSample> Path(double startX, double startY, double targetX, double targetY, double speed) =>
        PointerTrajectory.BuildRandomized(startX, startY, targetX, targetY, speed * PointerPace, _random,
            new PointerStyle(Curvature, CurveSide, SampleMinMs, SampleMaxMs));

    /// <summary>
    /// Where to land inside a target of this size, relative to its top-left corner: near the centre, never
    /// closer than a quarter of the way to an edge, so the press always lands on the target.
    /// </summary>
    public (double X, double Y) Aim(double width, double height)
    {
        double Offset(double size) => Math.Clamp(Gaussian() * AimSpread * .5, -.25, .25) * size;
        return (width / 2 + Offset(width), height / 2 + Offset(height));
    }

    /// <summary>How long a mouse button stays down for one press.</summary>
    public int PressHold() => Between(PressMinMs, PressMaxMs);

    /// <summary>Delay before typing <paramref name="next"/>, after <paramref name="previous"/> (null for the first character).</summary>
    public int KeyDelay(string? previous, string next, double speed = 1)
    {
        var delay = KeyMeanMs * Math.Exp(Gaussian() * KeyJitter - KeyJitter * KeyJitter / 2);
        if (_burstLeft > 0) { _burstLeft--; delay *= .5; }
        else if (_random.NextDouble() < BurstChance) _burstLeft = _random.Next(2, 7);
        if (previous is " " or "\t") delay += WordPauseMs * Range(.3, 1.3);
        else if (previous is "." or "," or ";" or ":" or "!" or "?" or "\n") delay += PunctuationPauseMs * Range(.4, 1.4);
        if (previous != null && char.IsUpper(next, 0) != char.IsUpper(previous, 0)) delay += KeyMeanMs * Range(.1, .5); // shift on/off
        if (_random.NextDouble() < HesitationChance) delay += Range(250, 1300);
        return (int)Math.Clamp(delay / Math.Clamp(speed, .1, 10), 12, 2500);
    }

    /// <summary>One wheel notch for the remaining distance (signed), never past the destination.</summary>
    public double WheelDelta(double remaining)
    {
        var size = Math.Abs(remaining);
        var step = Math.Clamp(size * WheelShare * Range(.7, 1.3), Math.Min(size, 4), Between(WheelStepMin, WheelStepMax));
        return Math.Sign(remaining) * Math.Min(size, step);
    }

    /// <summary>
    /// Pause after one wheel notch: this run's pace, sometimes a longer reading pause, and longer pauses as the
    /// destination gets close (<paramref name="remaining"/> pixels away), so the scroll eases in.
    /// </summary>
    public int WheelPause(double speed = 1, double remaining = double.PositiveInfinity)
    {
        var pause = (double)Between(WheelPauseMinMs, WheelPauseMaxMs);
        var left = Math.Abs(remaining);
        if (left < ApproachDistance) pause *= 1 + (ApproachSlowdown - 1) * (1 - left / ApproachDistance);
        if (_random.NextDouble() < ReadingPauseChance) pause += Range(150, 700);
        return (int)Math.Clamp(pause / Math.Clamp(speed, .1, 10), 6, 1500);
    }

    /// <summary>The recorded wait before an action, varied in this run's pace. Explicit wait steps do not use this.</summary>
    public int BeforeAction(int recordedMs) =>
        (int)Math.Clamp(recordedMs * ThinkPace * (.75 + _random.NextDouble() * .6) + _random.Next(40, 241), 0, 3600000);

    /// <summary>A short note for the run log.</summary>
    public string Describe() => string.Format(CultureInfo.InvariantCulture,
        "Input style for this run: pointer {0:0.00}× pace, curve {1:0.0}; typing about {2:0} ms per key; scroll {3}–{4} px per notch.",
        PointerPace, Curvature, KeyMeanMs, WheelStepMin, WheelStepMax);
}
