namespace FrameLift.Scaler;

public enum FrameGenMode
{
    /// <summary>No new frames: only upscaling, and every captured frame is shown at once.</summary>
    Off,
    /// <summary>One new frame for every display refresh, at the right moment between the two latest real frames. Suits any refresh rate.</summary>
    MatchRefresh,
    /// <summary>A fixed number of frames per real frame (2 = double). Smoothest when the display refresh is that multiple of the game's frame rate.</summary>
    Fixed,
}

/// <summary>What to show on one display refresh: a real or generated frame, as a position between the two latest real frames.</summary>
/// <param name="T">0 shows the older real frame, 1 the newer. Between is a generated frame.</param>
/// <param name="Present">False when there is nothing new to show and the previous picture can stay.</param>
public readonly record struct Phase(float T, bool Present);

/// <summary>
/// Decides, once per display refresh, which moment between the two latest real frames to show. This is the part of frame generation that makes
/// it feel smooth or stuttery, so it is kept free of any graphics code and tested on its own.
///
/// Generated frames are always <i>between</i> two real frames, never a guess at the future, so the picture runs one real frame behind the game.
/// That delay is the price of frame generation; the planner does not add any more of its own.
/// </summary>
public sealed class PhasePlanner
{
    private readonly FrameGenMode _mode;
    private readonly int _multiplier;
    private readonly Queue<float> _queue = new();
    private double _lastArrival = double.NaN, _interval = double.NaN;
    private float _lastT = 1f;
    private bool _haveTwo;
    private bool _unchanged;

    /// <param name="refreshHz">The display's refresh rate. When the game already runs at about that rate, frame generation is skipped: it would only add delay.</param>
    public PhasePlanner(FrameGenMode mode, int multiplier = 2, double refreshHz = 60)
    {
        _mode = mode; _multiplier = Math.Clamp(multiplier, 2, 8); RefreshHz = refreshHz;
    }

    public double RefreshHz { get; set; }

    /// <summary>The game's frame rate as measured from arrivals, or 0 until there are two frames.</summary>
    public double BaseFps => double.IsNaN(_interval) || _interval <= 0 ? 0 : 1000.0 / _interval;

    /// <summary>True when frames are being generated; false for plain upscaling (mode off, a game already at the display's rate, or no second frame yet).</summary>
    public bool Generating => _mode != FrameGenMode.Off && _haveTwo && !AlreadyFast;

    private bool AlreadyFast => BaseFps >= RefreshHz * 0.9;

    /// <summary>Call when the capture delivers a new real frame, with a clock in milliseconds.</summary>
    public void OnNewFrame(double nowMs)
    {
        if (!double.IsNaN(_lastArrival))
        {
            double gap = nowMs - _lastArrival;
            // A long pause (loading screen, alt-tab) must not become the expected frame time, so it resets rather than averages in.
            if (gap > 500 || gap <= 0) { _interval = double.NaN; _haveTwo = false; _queue.Clear(); }
            else
            {
                _interval = double.IsNaN(_interval) ? gap : _interval * 0.8 + gap * 0.2;
                _haveTwo = true;
            }
        }
        _lastArrival = nowMs;
        _unchanged = false;
        _queue.Clear();
        _lastT = 0f;

        if (_mode == FrameGenMode.Fixed && _haveTwo && !AlreadyFast)
            for (int j = 0; j < _multiplier; j++) _queue.Enqueue((float)j / _multiplier);
    }

    /// <summary>Call once per display refresh.</summary>
    public Phase Next(double nowMs)
    {
        if (double.IsNaN(_lastArrival)) return new Phase(1f, false);

        if (!Generating)
        {
            // Upscale only: show each real frame once, as soon as it arrives. Nothing to do on refreshes in between.
            if (_unchanged) return new Phase(1f, false);
            _unchanged = true;
            return new Phase(1f, true);
        }

        if (_mode == FrameGenMode.Fixed)
        {
            if (_queue.Count > 0) { _lastT = _queue.Dequeue(); return new Phase(_lastT, true); }
            return new Phase(_lastT, false);        // the display runs faster than the plan: hold the last picture
        }

        // Match refresh: the picture shown is one real frame old, so right after frame N arrives the older frame P is on screen (t = 0)
        // and a whole frame time later it is N (t = 1).
        float t = (float)Math.Clamp((nowMs - _lastArrival) / _interval, 0, 1);
        return new Phase(t, true);
    }
}
