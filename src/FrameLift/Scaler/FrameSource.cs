using Vortice.Direct3D11;
using Vortice.DXGI;

namespace FrameLift.Scaler;

public enum AcquireResult { Nothing, NewFrame, SizeChanged, Lost }

/// <summary>Where the real game frames come from. The live one captures the desktop; tests supply moving patterns.</summary>
public interface IFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>Waits up to the timeout for a new frame.</summary>
    AcquireResult Acquire(int timeoutMs);
    /// <summary>Puts the latest frame into <paramref name="rgbaFrame"/>, which must be <see cref="Width"/> by <see cref="Height"/>.</summary>
    void CopyTo(ID3D11Texture2D rgbaFrame);
}

/// <summary>
/// Captures the game's window from the desktop picture (DXGI Desktop Duplication). It copies only the game window's area, and only on the GPU:
/// nothing is read back to the CPU, saved or sent anywhere. The game must be in a window or borderless: a true exclusive full-screen game
/// bypasses the desktop and cannot be captured this way.
/// </summary>
internal sealed class DesktopCapture : IFrameSource
{
    private readonly GpuScaler _gpu;
    private readonly IntPtr _target;
    private readonly IDXGIOutput1 _output;
    private readonly ScreenRect _monitor;
    private IDXGIOutputDuplication _dup;
    private ID3D11Texture2D? _latest;

    public int Width { get; private set; }
    public int Height { get; private set; }

    private DesktopCapture(GpuScaler gpu, IntPtr target, IDXGIOutput1 output, ScreenRect monitor, IDXGIOutputDuplication dup)
    {
        _gpu = gpu; _target = target; _output = output; _monitor = monitor; _dup = dup;
        var r = Region();
        Width = r.Width; Height = r.Height;
    }

    /// <summary>Finds the GPU and output that show the window and starts capturing it. Null with a reason when that is not possible.</summary>
    public static (DesktopCapture Capture, GpuScaler Gpu, string Device, ScreenRect Monitor)? Create(IntPtr target, out string? problem)
    {
        problem = null;
        var mon = ScalerNative.MonitorOf(target);
        if (mon is null) { problem = "The game window could not be found on a screen."; return null; }
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter is not null; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output is not null; o++)
            {
                if (!string.Equals(output.Description.DeviceName, mon.Value.Device, StringComparison.OrdinalIgnoreCase)) { output.Dispose(); continue; }
                GpuScaler? gpu = null;
                try
                {
                    gpu = GpuScaler.Create(adapter);
                    var out1 = output.QueryInterface<IDXGIOutput1>();
                    var dup = out1.DuplicateOutput(gpu.Device);
                    return (new DesktopCapture(gpu, target, out1, mon.Value.Bounds, dup), gpu, mon.Value.Device, mon.Value.Bounds);
                }
                catch (Exception e)
                {
                    gpu?.Dispose();
                    problem = "Windows would not let FrameLift capture that screen: " + e.Message;
                    return null;
                }
            }
            adapter.Dispose();
        }
        problem = "No graphics adapter drives the screen the game is on.";
        return null;
    }

    /// <summary>The game window's client area, clipped to its monitor, in monitor coordinates.</summary>
    private ScreenRect Region()
    {
        var c = ScalerNative.ClientRectOnScreen(_target);
        int l = Math.Max(c.Left, _monitor.Left) - _monitor.Left, t = Math.Max(c.Top, _monitor.Top) - _monitor.Top;
        int r = Math.Min(c.Right, _monitor.Right) - _monitor.Left, b = Math.Min(c.Bottom, _monitor.Bottom) - _monitor.Top;
        return r > l && b > t ? new ScreenRect(l, t, r, b) : default;
    }

    /// <summary>Where the game's picture is on screen. Used to place the overlay exactly over it when no scaling is wanted.</summary>
    public ScreenRect ScreenRegion
    {
        get { var r = Region(); return new ScreenRect(r.Left + _monitor.Left, r.Top + _monitor.Top, r.Right + _monitor.Left, r.Bottom + _monitor.Top); }
    }

    public AcquireResult Acquire(int timeoutMs)
    {
        var r = _dup.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out var info, out var resource);
        if (r.Failure)
        {
            if (r.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) return AcquireResult.Nothing;
            if (r.Code == Vortice.DXGI.ResultCode.AccessLost.Code) return AcquireResult.Lost;
            throw new InvalidOperationException("Screen capture failed: " + r);
        }
        try
        {
            if (info.LastPresentTime == 0) return AcquireResult.Nothing;     // only the mouse pointer moved
            var region = Region();
            if (region.Width < 16 || region.Height < 16) return AcquireResult.Nothing;   // minimised or tiny
            if (region.Width != Width || region.Height != Height)
            {
                Width = region.Width; Height = region.Height;
                _latest?.Dispose(); _latest = null;
                return AcquireResult.SizeChanged;
            }
            using var desktop = resource!.QueryInterface<ID3D11Texture2D>();
            _latest ??= _gpu.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = desktop.Description.Format,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            });
            _gpu.Context.CopySubresourceRegion(_latest, 0, 0, 0, 0, desktop, 0, new Vortice.Mathematics.Box(region.Left, region.Top, 0, region.Right, region.Bottom, 1));
            return AcquireResult.NewFrame;
        }
        finally { resource?.Dispose(); _dup.ReleaseFrame(); }
    }

    public void CopyTo(ID3D11Texture2D rgbaFrame)
    {
        if (_latest is null) return;
        _gpu.Upscale(_latest, rgbaFrame, 0f);     // same size: converts BGRA to the pipeline's RGBA
    }

    public void Dispose()
    {
        _latest?.Dispose();
        _dup.Dispose();
        _output.Dispose();
    }
}
