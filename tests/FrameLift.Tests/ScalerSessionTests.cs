using System.Diagnostics;
using System.Runtime.InteropServices;
using FrameLift.Scaler;
using Vortice.Direct3D11;

namespace FrameLift.Tests;

/// <summary>
/// Runs the whole scaler loop on the real GPU with a made-up game and an overlay window parked far off screen, so nothing appears on the
/// user's display. This covers the loop, the swap chain, the pacing and the stop paths. It cannot show how the real capture and overlay look.
/// </summary>
public sealed class ScalerSessionTests : IDisposable
{
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    private readonly GpuScaler _gpu = GpuScaler.Create(allowSoftware: true);
    private ScalerSession? _session;
    private static readonly ScreenRect OffScreen = new(-30000, -30000, -30000 + 1280, -30000 + 720);

    public void Dispose() { _session?.Dispose(); _gpu.Dispose(); }

    /// <summary>A pretend game: eight pre-made frames of a moving texture, handed out at a steady frame rate.</summary>
    private sealed class FakeGame : IFrameSource
    {
        private readonly GpuScaler _gpu; private readonly byte[][] _frames; private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly double _interval; private int _produced, _shown; public bool FailNext;
        public int Width { get; } public int Height { get; }
        public FakeGame(GpuScaler gpu, int w, int h, double fps)
        {
            _gpu = gpu; Width = w; Height = h; _interval = 1000.0 / fps;
            _frames = Enumerable.Range(0, 8).Select(i => Frame(w, h, i * 6)).ToArray();
        }
        private static byte[] Frame(int w, int h, int shift)
        {
            var b = new byte[w * h * 4];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                b[i] = (byte)(128 + 100 * Math.Sin((x - shift) * 0.11 + y * 0.05)); b[i + 1] = (byte)(128 + 90 * Math.Sin((x - shift) * 0.07 - y * 0.09));
                b[i + 2] = (byte)(128 + 80 * Math.Sin((y) * 0.13 + (x - shift) * 0.03)); b[i + 3] = 255;
            }
            return b;
        }
        public AcquireResult Acquire(int timeoutMs)
        {
            if (FailNext) throw new InvalidOperationException("pretend capture failure");
            double due = (_produced + 1) * _interval;
            double wait = due - _clock.Elapsed.TotalMilliseconds;
            if (wait > timeoutMs) { if (timeoutMs > 0) Thread.Sleep(timeoutMs); return AcquireResult.Nothing; }
            if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait));
            _produced++; return AcquireResult.NewFrame;
        }
        public void CopyTo(ID3D11Texture2D t) => _gpu.UploadInto(t, _frames[_shown++ % 8]);
        public void Dispose() { }
    }

    private ScalerSession Run(ScalerSettings s, FakeGame game, Func<bool>? alive = null, double hz = 74)
    {
        _session = new ScalerSession(_gpu, game, OffScreen, () => OffScreen, s, alive ?? (() => true), () => true, hz);
        _session.Start();
        return _session;
    }

    private static void WaitFor(Func<bool> cond, int ms = 6000) { var sw = Stopwatch.StartNew(); while (!cond() && sw.ElapsedMilliseconds < ms) Thread.Sleep(20); }

    [Fact]
    public void Frame_generation_shows_more_pictures_than_the_game_makes()
    {
        var game = new FakeGame(_gpu, 640, 360, fps: 30);
        var s = Run(new ScalerSettings { Mode = FrameGenMode.MatchRefresh }, game);
        Thread.Sleep(2500);
        var stats = s.Stats;

        Assert.Null(s.StoppedBecause);
        Assert.True(s.Running);
        Assert.InRange(stats.CapturedFps, 24, 34);
        Assert.True(stats.Generating, "frame generation never started");
        Assert.True(stats.ShownFps >= stats.CapturedFps * 1.8, $"showed {stats.ShownFps} pictures per second for {stats.CapturedFps} real frames");
        Assert.Equal(640, stats.SourceWidth);
        Assert.Equal(1280, stats.OutputWidth);
        s.Stop();
        Assert.False(s.Running);
        Assert.Null(s.StoppedBecause);                              // stopped on request, not by failure
    }

    [Fact]
    public void Upscaling_alone_shows_each_real_frame_once()
    {
        var game = new FakeGame(_gpu, 640, 360, fps: 30);
        var s = Run(new ScalerSettings { Mode = FrameGenMode.Off }, game);
        Thread.Sleep(2500);
        Assert.Null(s.StoppedBecause);
        Assert.False(s.Stats.Generating);
        Assert.InRange(s.Stats.ShownFps, s.Stats.CapturedFps - 3, s.Stats.CapturedFps + 3);
        s.Stop();
    }

    [Fact]
    public void Fixed_triple_shows_three_pictures_for_each_real_frame()
    {
        var game = new FakeGame(_gpu, 320, 180, fps: 20);
        var s = Run(new ScalerSettings { Mode = FrameGenMode.Fixed, Multiplier = 3 }, game, hz: 74);
        Thread.Sleep(2500);
        Assert.Null(s.StoppedBecause);
        Assert.InRange(s.Stats.ShownFps, s.Stats.CapturedFps * 2.5, s.Stats.CapturedFps * 3.5);
        s.Stop();
    }

    [Fact]
    public void A_game_that_closes_stops_the_scaler_and_says_why()
    {
        bool alive = true;
        var game = new FakeGame(_gpu, 320, 180, 30);
        var s = Run(new ScalerSettings(), game, () => alive);
        Thread.Sleep(600);
        alive = false;
        WaitFor(() => !s.Running);
        Assert.False(s.Running);
        Assert.Equal("The game closed.", s.StoppedBecause);
    }

    [Fact]
    public void A_failure_inside_the_loop_stops_it_cleanly_instead_of_leaving_an_overlay()
    {
        var game = new FakeGame(_gpu, 320, 180, 30);
        var s = Run(new ScalerSettings(), game);
        int stopped = 0; s.Stopped += () => Interlocked.Increment(ref stopped);
        Thread.Sleep(500);
        game.FailNext = true;
        WaitFor(() => !s.Running);
        Assert.False(s.Running);
        Assert.Contains("pretend capture failure", s.StoppedBecause);
        Assert.Equal(1, stopped);
    }

    [Fact]
    public void The_stop_hotkey_ends_the_scaler()
    {
        var game = new FakeGame(_gpu, 320, 180, 30);
        var s = Run(new ScalerSettings(), game);
        WaitFor(() => s.OverlayHandle != IntPtr.Zero);
        Thread.Sleep(300);
        PostMessage(s.OverlayHandle, 0x0312 /* WM_HOTKEY */, (IntPtr)0x46A1, IntPtr.Zero);
        WaitFor(() => !s.Running);
        Assert.False(s.Running);
        Assert.Null(s.StoppedBecause);                              // a request, not a failure
    }

    [Fact]
    public void Picture_is_fitted_to_the_screen_keeping_its_shape()
    {
        Assert.Equal((1920, 1080), ScalerSession.Fit(1280, 720, 1920, 1080, upscale: true));
        Assert.Equal((1440, 1080), ScalerSession.Fit(1280, 960, 1920, 1080, upscale: true));       // 4:3 gets bars at the sides
        Assert.Equal((1366, 768), ScalerSession.Fit(1366, 768, 1366, 768, upscale: true));
        Assert.Equal((1280, 720), ScalerSession.Fit(1280, 720, 1920, 1080, upscale: false));       // not scaling: own size
    }
}
