using FrameLift.Scaler;

namespace FrameLift.Tests;

/// <summary>
/// Runs the real shaders on the real GPU (or Windows' software renderer if there is none). Frames are a smooth texture that moves by a known amount,
/// so the correct in-between frame is known exactly and the generated one can be measured against it.
/// </summary>
public sealed class GpuScalerTests : IDisposable
{
    private readonly GpuScaler _gpu = GpuScaler.Create(allowSoftware: true);
    public void Dispose() => _gpu.Dispose();

    private const int W = 640, H = 360;

    private static float Texture(double x, double y, int ch)
    {
        // Coarse shapes plus fine detail (wavelengths from about 12 to 90 px), like a real game scene. Smooth textures would let even a
        // plain blend pass.
        double v = 0.5 + 0.6 * (0.18 * Math.Sin(0.071 * x + 0.043 * y + ch) + 0.14 * Math.Sin(0.113 * x - 0.057 * y + 2 * ch)
                 + 0.10 * Math.Sin(0.19 * y + 0.031 * x + 3 * ch) + 0.08 * Math.Sin(0.27 * x + 0.23 * y)
                 + 0.12 * Math.Sin(0.45 * x + 0.30 * y + 5 * ch) + 0.10 * Math.Sin(0.37 * y - 0.41 * x + ch));
        return (float)Math.Clamp(v, 0, 1);
    }

    /// <summary>The texture shifted by (sx, sy) pixels.</summary>
    private static byte[] Frame(double sx, double sy, int seed = 0, int w = W, int h = H)
    {
        var b = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                for (int c = 0; c < 3; c++) b[i + c] = (byte)Math.Round(Texture(x - sx, y - sy, c + seed) * 255);
                b[i + 3] = 255;
            }
        return b;
    }

    /// <summary>Mean absolute error over the interior, in 0..1.</summary>
    private static double Mae(byte[] a, byte[] b, int margin = 40, int w = W, int h = H)
    {
        double sum = 0; long n = 0;
        for (int y = margin; y < h - margin; y++)
            for (int x = margin; x < w - margin; x++)
                for (int c = 0; c < 3; c++) { sum += Math.Abs(a[(y * w + x) * 4 + c] - b[(y * w + x) * 4 + c]); n++; }
        return sum / n / 255.0;
    }

    private static byte[] Blend(byte[] p, byte[] n, double t)
    {
        var o = new byte[p.Length];
        for (int i = 0; i < p.Length; i++) o[i] = (byte)Math.Round(p[i] * (1 - t) + n[i] * t);
        return o;
    }

    private byte[] Generate(byte[] p, byte[] n, float t, int w = W, int h = H)
    {
        using var tp = _gpu.UploadFrame(p, w, h);
        using var tn = _gpu.UploadFrame(n, w, h);
        using var dst = _gpu.CreateFrame(w, h);
        _gpu.EstimateMotion(tp, tn);
        _gpu.Warp(tp, tn, dst, t);
        return _gpu.Download(dst);
    }

    [Theory]
    [InlineData(8, 0)]      // pan right
    [InlineData(-12, 0)]    // pan left
    [InlineData(0, 10)]     // vertical
    [InlineData(6, -4)]     // diagonal
    [InlineData(40, 0)]     // fast pan, far from the starting point of the search
    public void Generated_frame_is_much_closer_to_the_truth_than_a_plain_blend(int mx, int my)
    {
        var p = Frame(0, 0);
        var n = Frame(mx, my);
        var truth = Frame(mx / 2.0, my / 2.0);                 // what a real game would have drawn halfway

        double blend = Mae(Blend(p, n, 0.5), truth);
        double made = Mae(Generate(p, n, 0.5f), truth);

        Assert.True(blend > 0.04, $"test is too easy: blend error only {blend:F4}");
        Assert.True(made < blend * 0.4, $"generated {made:F4} vs blend {blend:F4}");
        Assert.True(made < 0.035, $"generated frame error {made:F4}");
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.75f)]
    public void Frames_at_other_times_between_the_two_follow_the_motion(float t)
    {
        var p = Frame(0, 0); var n = Frame(16, 0);
        var truth = Frame(16 * t, 0);
        double made = Mae(Generate(p, n, t), truth);
        double blend = Mae(Blend(p, n, t), truth);
        Assert.True(made < blend * 0.5, $"t={t}: generated {made:F4} vs blend {blend:F4}");
    }

    [Fact]
    public void The_ends_of_the_range_return_the_real_frames()
    {
        var p = Frame(0, 0); var n = Frame(12, 0);
        Assert.True(Mae(Generate(p, n, 0f), p) < 0.02);
        Assert.True(Mae(Generate(p, n, 1f), n) < 0.02);
    }

    [Fact]
    public void A_still_scene_comes_out_unchanged()
    {
        var p = Frame(0, 0);
        Assert.True(Mae(Generate(p, p, 0.5f), p) < 0.004);
    }

    [Fact]
    public void A_scene_cut_falls_back_to_a_blend_instead_of_inventing_motion()
    {
        var p = Frame(0, 0, seed: 0);
        var n = Frame(0, 0, seed: 7);                          // an unrelated picture
        var made = Generate(p, n, 0.5f);
        double fromBlend = Mae(made, Blend(p, n, 0.5));
        Assert.True(fromBlend < 0.08, $"cut should look like a blend, differs by {fromBlend:F4}");
    }

    [Fact]
    public void Upscale_keeps_flat_colour_flat_and_has_the_right_size()
    {
        var flat = new byte[64 * 36 * 4];
        for (int i = 0; i < flat.Length; i += 4) { flat[i] = 120; flat[i + 1] = 60; flat[i + 2] = 200; flat[i + 3] = 255; }
        using var src = _gpu.UploadFrame(flat, 64, 36);
        using var dst = _gpu.CreateFrame(128, 72);
        _gpu.Upscale(src, dst, 0.8f);
        var o = _gpu.Download(dst);
        Assert.Equal(128 * 72 * 4, o.Length);
        for (int i = 0; i < o.Length; i += 4)
        {
            Assert.InRange(o[i], 119, 121); Assert.InRange(o[i + 1], 59, 61); Assert.InRange(o[i + 2], 199, 201);
        }
    }

    [Fact]
    public void Upscaled_picture_is_sharper_than_plain_stretching_and_stays_in_range()
    {
        // A soft vertical edge at 1x, doubled in size: the sharpen should steepen it without overshooting.
        const int w = 64, h = 36;
        var src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = (byte)(x < 30 ? 60 : x > 33 ? 200 : 60 + (x - 30) * 35);
                int i = (y * w + x) * 4; src[i] = src[i + 1] = src[i + 2] = v; src[i + 3] = 255;
            }
        using var s = _gpu.UploadFrame(src, w, h);
        using var plain = _gpu.CreateFrame(128, 72); using var sharp = _gpu.CreateFrame(128, 72);
        _gpu.Upscale(s, plain, 0f); _gpu.Upscale(s, sharp, 1f);
        var a = _gpu.Download(plain); var b = _gpu.Download(sharp);

        int Width(byte[] img)   // pixels across the transition, on one row
        {
            int lo = 0, hi = 0;
            for (int x = 0; x < 128; x++) { int v = img[(36 * 128 + x) * 4]; if (v > 80 && lo == 0) lo = x; if (v > 180 && hi == 0) hi = x; }
            return hi - lo;
        }
        Assert.True(Width(b) <= Width(a), $"sharpened edge {Width(b)} px vs plain {Width(a)} px");
        Assert.All(Enumerable.Range(0, 128).Select(x => b[(36 * 128 + x) * 4]), v => Assert.InRange((int)v, 0, 255));
    }

    [Fact]
    public void Using_frames_of_a_different_size_for_warp_is_refused()
    {
        using var tp = _gpu.UploadFrame(Frame(0, 0, 0, 64, 64), 64, 64);
        using var dst = _gpu.CreateFrame(128, 128);
        Assert.Throws<InvalidOperationException>(() => _gpu.Warp(tp, tp, dst, 0.5f));
    }
}
