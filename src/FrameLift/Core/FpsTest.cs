namespace FrameLift.Core;

/// <summary>One measured piece of a test.</summary>
public sealed record FpsPiece(bool Boost, double AvgFps, double Low1Fps);

public enum FpsVerdict { NoClearDifference, Better, Worse }

/// <param name="ChangePercent">How much higher (or lower) the second side is.</param>
/// <param name="NoisePercent">The 95 % margin of error on that change: what this game varies by with nothing changed.</param>
public sealed record FpsMetric(double First, double Second, double ChangePercent, double NoisePercent, FpsVerdict Verdict);

/// <param name="CapFps">Set when both sides sit on the same frame limit (VSync or an FPS cap), which hides any difference.</param>
public sealed record FpsComparison(FpsMetric Avg, FpsMetric Low1, int? CapFps);

/// <summary>Decides whether two sets of measurements really differ. Pure maths.</summary>
public static class FpsCompare
{
    // Two-sided 95 % Student t, by degrees of freedom (index 0 unused). Few pieces means a wide margin, on purpose.
    private static readonly double[] T95 = { 0, 12.71, 4.30, 3.18, 2.78, 2.57, 2.45, 2.36, 2.31, 2.26, 2.23 };
    private static readonly int[] CommonCaps = { 30, 40, 45, 60, 72, 75, 90, 100, 120, 144, 165, 240 };

    /// <param name="minPercent">A smaller change is never called real, however steady the numbers are.</param>
    public static FpsComparison Compare(IReadOnlyList<FpsPiece> first, IReadOnlyList<FpsPiece> second, double minPercent, int? refreshHz = null)
    {
        var avg = Metric(first.Select(p => p.AvgFps).ToArray(), second.Select(p => p.AvgFps).ToArray(), minPercent);
        // The slowest 1 % rests on a handful of frames, so it needs a clearer change before it means anything.
        var low = Metric(first.Select(p => p.Low1Fps).ToArray(), second.Select(p => p.Low1Fps).ToArray(), Math.Max(5, minPercent));
        var caps = refreshHz is int hz ? CommonCaps.Append(hz) : CommonCaps;
        int? cap = caps.Where(c => Near(avg.First, c) && Near(avg.Second, c)).OrderBy(c => Math.Abs(avg.First - c)).Select(c => (int?)c).FirstOrDefault();
        return new FpsComparison(avg, low, cap);
    }

    private static bool Near(double fps, int cap) => Math.Abs(fps - cap) <= cap * 0.015;

    private static FpsMetric Metric(double[] a, double[] b, double minPercent)
    {
        if (a.Length < 2 || b.Length < 2) throw new ArgumentException("Each side needs at least two pieces.");
        double ma = a.Average(), mb = b.Average(), va = Variance(a, ma) / a.Length, vb = Variance(b, mb) / b.Length;
        double margin = 0;
        if (va + vb > 0)
        {
            // Welch: the two sides may be unequally noisy, for example when one of them is running hot.
            double df = (va + vb) * (va + vb) / (va * va / (a.Length - 1) + vb * vb / (b.Length - 1));
            margin = T95[Math.Clamp((int)df, 1, T95.Length - 1)] * Math.Sqrt(va + vb);
        }
        double change = (mb - ma) / ma * 100, noise = margin / ma * 100;
        var verdict = Math.Abs(change) < minPercent || Math.Abs(change) <= noise ? FpsVerdict.NoClearDifference
            : change > 0 ? FpsVerdict.Better : FpsVerdict.Worse;
        return new FpsMetric(ma, mb, change, noise, verdict);
    }

    private static double Variance(double[] x, double mean) => x.Sum(v => (v - mean) * (v - mean)) / (x.Length - 1);
}

public enum FpsTestState { WaitingForGame, Settling, Measuring, Done, Failed }

/// <summary>
/// Runs a test as a list of short pieces while the user plays. It only keeps time and collects frames: the caller switches
/// Boost to <see cref="WantBoost"/> and calls <see cref="Tick"/> a few times a second. Time only counts while the game is in
/// front, because many games slow themselves down in the background; leaving the game starts the current piece again.
/// </summary>
public sealed class FpsTest
{
    /// <summary>Off and on alternate so that heat building up over the test falls evenly on both (off, on, on, off, then mirrored).</summary>
    public static readonly IReadOnlyList<bool?> BoostPlan = new bool?[] { false, true, true, false, true, false, false, true };
    /// <summary>Measure things as they are, without touching Boost.</summary>
    public static readonly IReadOnlyList<bool?> PlainPlan = new bool?[] { null, null, null, null };

    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(6), Measure = TimeSpan.FromSeconds(15), GiveUp = TimeSpan.FromMinutes(3);

    private readonly object _gate = new();
    private readonly IReadOnlyList<bool?> _plan;
    private readonly List<FpsPiece> _pieces = new();
    private readonly List<double> _frames = new();
    private DateTime _since;
    private TimeSpan _elapsed;

    public FpsTest(IReadOnlyList<bool?> plan, DateTime now) { _plan = plan; _since = now; }

    public FpsTestState State { get; private set; } = FpsTestState.WaitingForGame;
    public string? Error { get; private set; }
    public IReadOnlyList<FpsPiece> Pieces => _pieces;
    public int PieceCount => _plan.Count;
    public bool Finished => State is FpsTestState.Done or FpsTestState.Failed;

    /// <summary>What Boost must be right now, or null when this test leaves it alone.</summary>
    public bool? WantBoost => _pieces.Count < _plan.Count ? _plan[_pieces.Count] : null;

    public double Progress => Math.Min(1, (_pieces.Count + (Finished ? 0 : _elapsed / (Settle + Measure))) / _plan.Count);

    /// <summary>One frame time in ms. May come from any thread.</summary>
    public void Frame(double ms)
    {
        if (ms <= 0 || !double.IsFinite(ms)) return;
        lock (_gate) if (State == FpsTestState.Measuring) _frames.Add(ms);
    }

    public void Fail(string why) { lock (_gate) { if (!Finished) { State = FpsTestState.Failed; Error = why; } } }

    /// <param name="boost">Whether Boost is on right now.</param>
    public void Tick(DateTime now, bool gameInFront, bool boost)
    {
        lock (_gate)
        {
            if (Finished) return;
            if (!gameInFront || (WantBoost is bool want && want != boost))
            {
                if (State != FpsTestState.WaitingForGame) { State = FpsTestState.WaitingForGame; _since = now; }
                _elapsed = TimeSpan.Zero;
                _frames.Clear();
                if (now - _since > GiveUp) { State = FpsTestState.Failed; Error = "The game was not in front for three minutes, so the test stopped."; }
                return;
            }
            if (State == FpsTestState.WaitingForGame) { State = FpsTestState.Settling; _since = now; }
            _elapsed = now - _since;
            if (State == FpsTestState.Settling && _elapsed >= Settle) { State = FpsTestState.Measuring; _frames.Clear(); }
            if (State != FpsTestState.Measuring || _elapsed < Settle + Measure) return;

            if (Summarize(_frames) is not { } s)
            {
                State = FpsTestState.Failed;
                Error = "No frames came from this app. Pick the game's own window, not its launcher.";
                return;
            }
            _pieces.Add(new FpsPiece(boost, s.AvgFps, s.Low1Fps));
            _frames.Clear();
            _elapsed = TimeSpan.Zero;
            _since = now;
            State = _pieces.Count == _plan.Count ? FpsTestState.Done : FpsTestState.Settling;
        }
    }

    private static FrameSummary? Summarize(List<double> ms)
    {
        var w = new FrameWindow(TimeSpan.FromHours(1));
        foreach (var m in ms) w.Add(m, DateTime.MinValue);
        return w.Summary();
    }
}
