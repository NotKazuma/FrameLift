using System.Net;
using System.Net.Http;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class PerformanceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-perf-" + Guid.NewGuid().ToString("N"));
    private string File1 => Path.Combine(_dir, "history.json");
    private static readonly DateTime T0 = new(2027, 1, 1, 20, 0, 0);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static List<FpsPiece> P(params double[] fps) => fps.Select(f => new FpsPiece(false, f, f * 0.7)).ToList();

    // ---- is it real? ----

    [Fact]
    public void Steady_gain_is_real_and_steady_loss_is_worse()
    {
        Assert.Equal(FpsVerdict.Better, FpsCompare.Compare(P(50, 51, 50, 51), P(56, 55, 56, 55), 2).Avg.Verdict);
        Assert.Equal(FpsVerdict.Worse, FpsCompare.Compare(P(56, 55, 56, 55), P(50, 51, 50, 51), 2).Avg.Verdict);
    }

    [Fact]
    public void The_same_gain_in_a_jumpy_game_is_not_called_real()
    {
        var c = FpsCompare.Compare(P(40, 62, 45, 55), P(46, 66, 50, 60), 2);
        Assert.Equal(FpsVerdict.NoClearDifference, c.Avg.Verdict);
        Assert.True(c.Avg.NoisePercent > c.Avg.ChangePercent);
    }

    [Fact]
    public void Tiny_change_is_ignored_even_without_noise() =>
        Assert.Equal(FpsVerdict.NoClearDifference, FpsCompare.Compare(P(50, 50, 50, 50), P(50.5, 50.5, 50.5, 50.5), 2).Avg.Verdict);

    [Fact]
    public void Random_noise_rarely_looks_like_a_win()
    {
        var r = new Random(7);
        double N() => 60 + 4 * Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
        int wrong = Enumerable.Range(0, 4000).Count(_ =>
            FpsCompare.Compare(P(N(), N(), N(), N()), P(N(), N(), N(), N()), 2).Avg.Verdict != FpsVerdict.NoClearDifference);
        Assert.InRange(wrong, 40, 240); // at most about 5 %, and not zero, or the test could never find anything
    }

    [Fact]
    public void Frame_cap_is_pointed_out()
    {
        Assert.Equal(60, FpsCompare.Compare(P(60, 59.9, 60, 60), P(60, 60, 59.8, 60), 2).CapFps);
        Assert.Equal(74, FpsCompare.Compare(P(74, 74, 74, 74), P(74, 74, 73.9, 74), 2, 74).CapFps);
        Assert.Null(FpsCompare.Compare(P(50, 51, 50, 51), P(60, 60, 60, 60), 2).CapFps);
    }

    // ---- running the test ----

    /// <summary>Plays the whole plan like the window does: 4 ticks a second, Boost switched on request.</summary>
    private static FpsTest Play(IReadOnlyList<bool?> plan, Func<bool, double> frameMs, Func<double, bool>? inFront = null, int maxSeconds = 600)
    {
        var now = T0; var boost = false;
        var t = new FpsTest(plan, now);
        for (int i = 0; i < maxSeconds * 4 && !t.Finished; i++)
        {
            bool front = inFront?.Invoke(i / 4.0) ?? true;
            if (front && t.WantBoost is bool w) boost = w;
            t.Tick(now, front, boost);
            for (int f = 0; f < 15; f++) t.Frame(frameMs(boost));
            now = now.AddMilliseconds(250);
        }
        return t;
    }

    [Fact]
    public void Boost_test_measures_both_sides_evenly()
    {
        var t = Play(FpsTest.BoostPlan, b => b ? 10 : 20);
        Assert.Equal(FpsTestState.Done, t.State);
        Assert.Equal(4, t.Pieces.Count(p => p.Boost));
        Assert.All(t.Pieces, p => Assert.Equal(p.Boost ? 100 : 50, p.AvgFps, 3));
        Assert.Equal(1, t.Progress);
        // Balanced order: a steady slowdown over the test adds up the same on both sides.
        var on = FpsTest.BoostPlan.Select((b, i) => (b, i)).Where(x => x.b == true).Sum(x => x.i);
        Assert.Equal(FpsTest.BoostPlan.Count * (FpsTest.BoostPlan.Count - 1) / 2 - on, on);
    }

    [Fact]
    public void Leaving_the_game_restarts_the_piece_and_drops_its_frames()
    {
        // Out of the game from 10 s to 20 s, where it "runs" at 5 FPS. None of that may be counted.
        double sec = 0;
        var t = Play(FpsTest.PlainPlan, _ => sec is > 10 and < 20 ? 200 : 20, s => { sec = s; return s is < 10 or > 20; });
        Assert.Equal(FpsTestState.Done, t.State);
        Assert.All(t.Pieces, p => Assert.Equal(50, p.AvgFps, 3));
    }

    [Fact]
    public void Test_gives_up_when_the_game_never_comes_to_the_front()
    {
        var t = Play(FpsTest.PlainPlan, _ => 20, _ => false);
        Assert.Equal(FpsTestState.Failed, t.State);
        Assert.Contains("not in front", t.Error);
    }

    [Fact]
    public void App_that_draws_nothing_fails_with_a_hint()
    {
        var t = Play(FpsTest.PlainPlan, _ => 0);
        Assert.Equal(FpsTestState.Failed, t.State);
        Assert.Contains("launcher", t.Error);
    }

    // ---- history ----

    private static GameSession S(int day, double? fps, int cpu = 80, bool throttled = false, string game = "Game") =>
        new(game, T0.AddDays(day), 30, fps, fps * 0.7, cpu, cpu + 8, 70, 75, throttled);

    [Fact]
    public void Recorder_averages_temperatures_and_skips_short_sessions()
    {
        var r = new SessionRecorder();
        Assert.Null(r.Finish(T0, null));
        r.Start("Game", T0);
        r.Observe(80, null, false); r.Observe(90, null, true); r.Observe(null, null, false);
        var s = r.Finish(T0.AddMinutes(30), new FrameSummary(55, 40, 1000))!;
        Assert.Equal((85, 90, null, 30, true), (s.CpuAvg!.Value, s.CpuMax!.Value, s.GpuMax, s.Minutes, s.Throttled));
        Assert.False(r.Recording);

        r.Start("Game", T0);
        Assert.Null(r.Finish(T0.AddMinutes(1), null));
        r.Start("Game", T0);
        Assert.Null(r.Finish(T0.AddMinutes(10), null)!.CpuMax); // nothing carries over from the session before
    }

    [Fact]
    public void History_survives_a_restart_and_is_capped_per_game()
    {
        var h = new GameHistory(File1);
        for (int i = 0; i < GameHistory.KeepPerGame + 5; i++) h.Add(S(i, 60));
        h.Add(S(500, 30, game: "Other"));
        h.SetBaseline(new FpsBaseline("Game", T0, true, P(50, 51), new List<string> { "tweak:a" }));

        var again = new GameHistory(File1);
        var games = again.ByGame();
        Assert.Equal(new[] { "Other", "Game" }, games.Select(g => g.Game));
        Assert.Equal(GameHistory.KeepPerGame, games[1].Sessions.Count);
        Assert.Equal(T0.AddDays(GameHistory.KeepPerGame + 4), games[1].Sessions[0].Start);
        Assert.Equal(50, again.Baseline("game")!.Pieces[0].AvgFps);
        again.Forget("GAME");
        Assert.Null(new GameHistory(File1).Baseline("Game"));
        Assert.Single(new GameHistory(File1).ByGame());
    }

    [Fact]
    public void Damaged_history_is_kept_aside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{ not json");
        Assert.Empty(new GameHistory(File1).ByGame());
        Assert.Equal("{ not json", File.ReadAllText(File1 + ".bad"));
    }

    [Fact]
    public void Trend_needs_enough_sessions_and_names_what_changed_with_it()
    {
        Assert.Null(GameHistory.Trend(new[] { S(3, 40), S(2, 60), S(1, 60) }));
        Assert.Null(GameHistory.Trend(new[] { S(5, null), S(4, 60), S(3, 60), S(2, 60), S(1, 60) }));
        Assert.Contains("as usual", GameHistory.Trend(new[] { S(4, 58), S(3, 60), S(2, 61), S(1, 59) }));
        var slow = GameHistory.Trend(new[] { S(4, 45, 92, true), S(3, 60), S(2, 61), S(1, 59) })!;
        Assert.Contains("slower", slow); Assert.Contains("12°C hotter", slow); Assert.Contains("throttling", slow);
        Assert.DoesNotContain("hotter", GameHistory.Trend(new[] { S(4, 75, 92), S(3, 60), S(2, 61), S(1, 59) }));
    }

    // ---- PresentMon setup ----

    private sealed class Stub(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public async Task Wrong_PresentMon_download_is_never_written()
    {
        var target = Path.Combine(_dir, "PresentMon.exe");
        await Assert.ThrowsAsync<InvalidDataException>(() => FpsMonitor.InstallAsync(new HttpClient(new Stub(new byte[1000])), target));
        Assert.False(File.Exists(target));
    }
}
