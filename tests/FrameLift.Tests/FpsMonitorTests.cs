using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class FpsMonitorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-fps-" + Guid.NewGuid().ToString("N"));
    public FpsMonitorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Arguments_target_the_game_and_read_csv_from_stdout()
    {
        var a = FpsMonitor.Arguments(4242);
        Assert.Contains("--process_id 4242", a);
        Assert.Contains("--output_stdout", a);
        Assert.Contains("--terminate_on_proc_exit", a);
    }

    [Fact]
    public void A_missing_file_is_reported_not_run()
    {
        Assert.Contains("not installed", FpsMonitor.Problem(Path.Combine(_dir, "nope.exe")));
    }

    [Fact]
    public void A_file_with_the_wrong_hash_is_refused()
    {
        // This is the safety net: FrameLift runs as administrator, so a swapped-in exe must never be started.
        var fake = Path.Combine(_dir, "PresentMon.exe");
        File.WriteAllText(fake, "MZ pretend to be PresentMon");
        Assert.Contains("will not run it", FpsMonitor.Problem(fake));

        using var m = new FpsMonitor();
        Assert.Contains("will not run it", m.Start(1234, fake));
        Assert.False(m.Running);
    }

    [Fact]
    public void Recorded_frames_feed_both_the_live_view_and_the_session_summary()
    {
        var clock = new DateTime(2026, 1, 1);
        using var m = new FpsMonitor(() => clock);
        Assert.Null(m.Live);
        for (int i = 0; i < 100; i++) { m.Record(16.0); clock = clock.AddMilliseconds(16); }
        Assert.InRange(m.Live!.AvgFps, 60, 64);
        Assert.Equal(100, m.Session!.Frames);

        clock = clock.AddSeconds(30);                    // the game goes quiet: live forgets, the session does not
        m.Record(16.0);
        Assert.Null(m.Live);
        Assert.Equal(101, m.Session!.Frames);
    }
}
