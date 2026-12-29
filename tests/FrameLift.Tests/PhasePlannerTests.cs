using FrameLift.Scaler;

namespace FrameLift.Tests;

public sealed class PhasePlannerTests
{
    /// <summary>Runs a game at <paramref name="gameFps"/> against a display at <paramref name="hz"/> for a while and returns every refresh's decision.</summary>
    private static List<(double Time, Phase Phase, int RealFrame)> Simulate(PhasePlanner p, double gameFps, double hz, double seconds = 3)
    {
        var log = new List<(double, Phase, int)>();
        double frame = 1000.0 / gameFps, vblank = 1000.0 / hz;
        double nextFrame = 0, nextV = vblank / 2;
        int real = 0;
        for (double now = 0; now < seconds * 1000;)
        {
            if (nextFrame <= nextV) { now = nextFrame; p.OnNewFrame(now); real++; nextFrame += frame; }
            else { now = nextV; log.Add((now, p.Next(now), real)); nextV += vblank; }
        }
        return log;
    }

    [Fact]
    public void Without_frame_generation_each_real_frame_is_shown_once_and_never_repeated()
    {
        var p = new PhasePlanner(FrameGenMode.Off, refreshHz: 60);
        var log = Simulate(p, 30, 60);
        var shown = log.Where(l => l.Phase.Present).ToList();
        Assert.All(shown, s => Assert.Equal(1f, s.Phase.T));
        Assert.InRange(shown.Count, 85, 91);                       // about 30 per second for 3 seconds
        Assert.False(p.Generating);
    }

    [Fact]
    public void Fixed_double_shows_the_older_frame_then_the_middle_for_every_real_frame()
    {
        var p = new PhasePlanner(FrameGenMode.Fixed, 2, refreshHz: 60);
        var log = Simulate(p, 30, 60, seconds: 2);
        var settled = log.Skip(20).Where(l => l.Phase.Present).Select(l => l.Phase.T).ToList();
        Assert.All(settled, t => Assert.True(t is 0f or 0.5f, $"unexpected phase {t}"));
        Assert.True(Math.Abs(settled.Count(t => t == 0f) - settled.Count(t => t == 0.5f)) <= 1);   // evenly alternating
        Assert.True(p.Generating);
    }

    [Fact]
    public void Fixed_triple_and_quadruple_use_evenly_spaced_phases()
    {
        var p3 = new PhasePlanner(FrameGenMode.Fixed, 3, refreshHz: 90);
        var t3 = Simulate(p3, 30, 90, seconds: 2).Skip(30).Where(l => l.Phase.Present).Select(l => Math.Round(l.Phase.T, 3)).Distinct().OrderBy(x => x).ToList();
        Assert.Equal(new[] { 0.0, 0.333, 0.667 }, t3);

        var p4 = new PhasePlanner(FrameGenMode.Fixed, 4, refreshHz: 120);
        var t4 = Simulate(p4, 30, 120, seconds: 2).Skip(30).Where(l => l.Phase.Present).Select(l => l.Phase.T).Distinct().OrderBy(x => x).ToList();
        Assert.Equal(new[] { 0f, 0.25f, 0.5f, 0.75f }, t4);
    }

    [Fact]
    public void Match_refresh_gives_a_new_picture_on_every_refresh_with_time_running_forward_inside_each_real_frame()
    {
        // 30 fps game on a 74 Hz display: not a whole multiple, which is exactly where fixed doubling would judder.
        var p = new PhasePlanner(FrameGenMode.MatchRefresh, refreshHz: 74);
        var log = Simulate(p, 30, 74, seconds: 3).Skip(30).ToList();

        Assert.All(log, l => Assert.True(l.Phase.Present));
        Assert.All(log, l => Assert.InRange(l.Phase.T, 0f, 1f));
        // Within one real frame, t must only ever go up (otherwise motion would visibly step backwards).
        foreach (var g in log.GroupBy(l => l.RealFrame))
        {
            var ts = g.Select(l => l.Phase.T).ToList();
            Assert.Equal(ts.OrderBy(x => x), ts);
        }
        // Roughly 74/30 = 2.5 refreshes per real frame, spread over the whole 0..1 range.
        var perFrame = log.GroupBy(l => l.RealFrame).Skip(1).Select(g => g.Count()).ToList();
        Assert.InRange(perFrame.Average(), 2.2, 2.8);
        Assert.True(log.Min(l => l.Phase.T) < 0.15f && log.Max(l => l.Phase.T) > 0.85f);
    }

    [Fact]
    public void A_game_already_running_at_the_display_rate_is_not_slowed_down_by_generation()
    {
        var p = new PhasePlanner(FrameGenMode.MatchRefresh, refreshHz: 60);
        var log = Simulate(p, 60, 60, seconds: 2).Skip(20).ToList();
        Assert.False(p.Generating);
        Assert.All(log.Where(l => l.Phase.Present), l => Assert.Equal(1f, l.Phase.T));
    }

    [Fact]
    public void The_game_frame_rate_is_measured_from_arrivals()
    {
        var p = new PhasePlanner(FrameGenMode.MatchRefresh, refreshHz: 144);
        Simulate(p, 40, 144, seconds: 2);
        Assert.InRange(p.BaseFps, 38, 42);
    }

    [Fact]
    public void A_long_pause_does_not_become_the_expected_frame_time()
    {
        var p = new PhasePlanner(FrameGenMode.MatchRefresh, refreshHz: 60);
        for (int i = 0; i < 10; i++) p.OnNewFrame(i * 33.3);
        Assert.InRange(p.BaseFps, 28, 32);
        p.OnNewFrame(10 * 33.3 + 4000);                   // a four-second loading screen
        Assert.False(p.Generating);                       // starts over rather than showing frames 4 seconds apart
        p.OnNewFrame(10 * 33.3 + 4033);
        Assert.InRange(p.BaseFps, 28, 32);
    }

    [Fact]
    public void Nothing_is_shown_before_the_first_frame_and_the_first_frame_is_shown_at_once()
    {
        var p = new PhasePlanner(FrameGenMode.MatchRefresh);
        Assert.False(p.Next(10).Present);
        p.OnNewFrame(20);
        var first = p.Next(25);
        Assert.True(first.Present);
        Assert.Equal(1f, first.T);
    }
}
