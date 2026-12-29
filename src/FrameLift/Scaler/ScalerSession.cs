using System.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace FrameLift.Scaler;

public sealed class ScalerSettings
{
    public FrameGenMode Mode { get; set; } = FrameGenMode.MatchRefresh;
    /// <summary>For <see cref="FrameGenMode.Fixed"/>: how many pictures per real frame.</summary>
    public int Multiplier { get; set; } = 2;
    /// <summary>Scale the game up to fill the screen. Off keeps the picture at its own size, right over the game window.</summary>
    public bool Upscale { get; set; } = true;
    /// <summary>0 to 1. How strongly edges are sharpened after scaling.</summary>
    public float Sharpness { get; set; } = 0.5f;
    /// <summary>Wait for the display's refresh before showing each picture. Off can tear but shows pictures a little sooner.</summary>
    public bool VSync { get; set; } = true;
    /// <summary>How many pictures may wait in the queue to the screen: 1 is the most responsive.</summary>
    public int MaxFrameLatency { get; set; } = 1;
    /// <summary>The key that stops the scaler together with Ctrl and Alt. 0x79 is F10.</summary>
    public uint HotkeyVirtualKey { get; set; } = 0x79;
}

/// <summary>Numbers the window shows while the scaler runs. Written by the scaler thread, read by the UI.</summary>
public sealed class ScalerStats
{
    public volatile int CapturedFps, ShownFps;
    public volatile int SourceWidth, SourceHeight, OutputWidth, OutputHeight;
    public volatile bool Generating;
    /// <summary>False while the game is not in front: the overlay steps aside and nothing is covered.</summary>
    public volatile bool OverlayShown;
    public double RefreshHz { get; set; }
    public double BaseFps { get; set; }
    /// <summary>Time to submit the motion search and frame build to the GPU. Not the GPU's own time, but it rises when the GPU is saturated.</summary>
    public double SubmitMs { get; set; }
}

/// <summary>
/// The running scaler: takes the game's frames, builds in-between frames, scales them and shows them on a click-through overlay, all on its own
/// thread. It stops itself when the game closes or any step fails, and always when asked (the hotkey, or <see cref="Stop"/>), so the overlay can
/// never be left stuck on screen.
/// </summary>
public sealed class ScalerSession : IDisposable
{
    private readonly GpuScaler _gpu;
    private readonly IFrameSource _source;
    private readonly ScalerSettings _settings;
    private readonly Func<bool> _targetAlive, _targetInFront;
    private readonly Func<ScreenRect> _overlayBounds;
    private readonly ScreenRect _monitor;
    private readonly double _refreshHz;
    private readonly Thread _thread;
    private volatile bool _stop;

    public ScalerStats Stats { get; } = new();
    /// <summary>Why the scaler stopped, or null when it was asked to.</summary>
    public string? StoppedBecause { get; private set; }
    public bool Running => _thread.IsAlive;
    /// <summary>The overlay window, once the thread has made it. Exposed so a test can post it a message.</summary>
    public IntPtr OverlayHandle { get; private set; }
    public event Action? Stopped;

    /// <param name="overlayBounds">Where the overlay goes. For a scaled picture it is the whole screen; unscaled, it is exactly the game window.</param>
    public ScalerSession(GpuScaler gpu, IFrameSource source, ScreenRect monitor, Func<ScreenRect> overlayBounds, ScalerSettings settings,
        Func<bool> targetAlive, Func<bool> targetInFront, double refreshHz, bool ownsGpuAndSource = false)
    {
        _gpu = gpu; _source = source; _monitor = monitor; _overlayBounds = overlayBounds; _settings = settings;
        _targetAlive = targetAlive; _targetInFront = targetInFront; _refreshHz = refreshHz; _owns = ownsGpuAndSource;
        _thread = new Thread(Run) { IsBackground = true, Name = "FrameLift scaler", Priority = ThreadPriority.AboveNormal };
    }

    private readonly bool _owns;

    public void Start() => _thread.Start();

    /// <summary>Starts a session on a real game window. Null and a reason when it cannot run.</summary>
    public static ScalerSession? Launch(IntPtr targetWindow, ScalerSettings settings, out string? problem)
    {
        problem = null;
        if (Environment.OSVersion.Version.Build < 19041) { problem = "The scaler needs Windows 10 version 2004 or newer."; return null; }
        if (!ScalerNative.IsWindow(targetWindow)) { problem = "The game window is gone."; return null; }
        var cap = DesktopCapture.Create(targetWindow, out problem);
        if (cap is null) return null;
        var (capture, gpu, device, monitor) = cap.Value;
        ScreenRect Bounds() => settings.Upscale ? monitor : capture.ScreenRegion;
        var session = new ScalerSession(gpu, capture, monitor, Bounds, settings,
            () => ScalerNative.IsWindow(targetWindow), () => ScalerNative.GetForegroundWindow() == targetWindow && !ScalerNative.IsIconic(targetWindow),
            ScalerNative.RefreshRate(device), ownsGpuAndSource: true);
        session.Start();
        return session;
    }

    public void Stop()
    {
        _stop = true;
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(3000);
    }

    public void Dispose()
    {
        Stop();
        if (_owns) { _source.Dispose(); _gpu.Dispose(); }
    }

    // ---- the loop -------------------------------------------------------------------------------------

    private void Run()
    {
        OverlayWindow? overlay = null;
        IDXGISwapChain1? swap = null;
        var textures = new List<ID3D11Texture2D>();
        try
        {
            var bounds = _overlayBounds();
            overlay = new OverlayWindow(bounds, _settings.HotkeyVirtualKey);
            OverlayHandle = overlay.Handle;
            if (!overlay.HiddenFromCapture) throw new InvalidOperationException("Windows would not hide the overlay from screen capture, so it would capture itself.");
            swap = CreateSwapChain(overlay, bounds);
            Stats.RefreshHz = _refreshHz;
            Stats.OutputWidth = bounds.Width; Stats.OutputHeight = bounds.Height;

            var planner = new PhasePlanner(_settings.Mode, _settings.Multiplier, _refreshHz);
            ID3D11Texture2D? prev = null, next = null, gen = null, scaled = null, full = null;
            int srcW = 0, srcH = 0;
            bool havePair = false;
            var clock = Stopwatch.StartNew();
            var secStart = 0.0; int captured = 0, shown = 0;
            double submitAcc = 0; int submitN = 0;

            void Rebuild()
            {
                foreach (var t in textures) t.Dispose();
                textures.Clear();
                srcW = _source.Width; srcH = _source.Height;
                ID3D11Texture2D Make(int w, int h) { var t = _gpu.CreateFrame(w, h); textures.Add(t); return t; }
                prev = Make(srcW, srcH); next = Make(srcW, srcH); gen = Make(srcW, srcH);
                var (fw, fh) = Fit(srcW, srcH, bounds.Width, bounds.Height, _settings.Upscale);
                scaled = fw == srcW && fh == srcH ? null : Make(fw, fh);
                // Black to start with: the bars around a picture that does not fill the screen are never drawn over, so they must begin black.
                full = _gpu.CreateBlackFrame(bounds.Width, bounds.Height); textures.Add(full);
                havePair = false;
                Stats.SourceWidth = srcW; Stats.SourceHeight = srcH;
            }
            Rebuild();

            while (!_stop && !overlay.StopRequested)
            {
                overlay.Pump();
                if (overlay.StopRequested) break;
                if (!_targetAlive()) { StoppedBecause = "The game closed."; break; }
                if (!_targetInFront()) { overlay.Show(false); Stats.OverlayShown = false; Thread.Sleep(40); continue; }   // alt-tabbed away: step aside, resume when back
                overlay.Show(true);
                Stats.OverlayShown = true;

                // While generating, a picture is due on every refresh, so never wait for the capture. Otherwise wait a short while for the next frame.
                int wait = planner.Generating ? 0 : 6;
                var got = _source.Acquire(wait);
                if (got == AcquireResult.Lost) { StoppedBecause = "Windows took the screen away from the scaler (a resolution change or a secure screen)."; break; }
                if (got == AcquireResult.SizeChanged)
                {
                    if (_overlayBounds().Width != bounds.Width && !_settings.Upscale) { StoppedBecause = "The game window changed size."; break; }
                    Rebuild();
                    planner = new PhasePlanner(_settings.Mode, _settings.Multiplier, _refreshHz);
                    continue;
                }
                if (got == AcquireResult.NewFrame)
                {
                    (prev, next) = (next, prev);               // the old "next" becomes "prev"; the freed one receives the new frame
                    var t0 = clock.Elapsed.TotalMilliseconds;
                    _source.CopyTo(next!);
                    planner.OnNewFrame(t0);
                    captured++;
                    if (havePair && planner.Generating) { _gpu.EstimateMotion(prev!, next!); }
                    havePair = true;
                    submitAcc += clock.Elapsed.TotalMilliseconds - t0; submitN++;
                }

                var phase = planner.Next(clock.Elapsed.TotalMilliseconds);
                if (!phase.Present) { Thread.Sleep(1); }
                else
                {
                    ID3D11Texture2D picture = next!;
                    if (planner.Generating && havePair)
                    {
                        _gpu.Warp(prev!, next!, gen!, phase.T);
                        picture = gen!;
                    }
                    ShowPicture(swap, picture, scaled, full!, bounds);
                    shown++;
                }

                Stats.Generating = planner.Generating;
                Stats.BaseFps = planner.BaseFps;
                var now = clock.Elapsed.TotalMilliseconds;
                if (now - secStart >= 1000)
                {
                    Stats.CapturedFps = (int)Math.Round(captured * 1000.0 / (now - secStart));
                    Stats.ShownFps = (int)Math.Round(shown * 1000.0 / (now - secStart));
                    Stats.SubmitMs = submitN > 0 ? submitAcc / submitN : 0;
                    secStart = now; captured = shown = 0; submitAcc = 0; submitN = 0;
                }
            }
        }
        catch (Exception e)
        {
            StoppedBecause = "The scaler stopped: " + e.Message;
        }
        finally
        {
            overlay?.Show(false);
            swap?.Dispose();
            foreach (var t in textures) t.Dispose();
            overlay?.Dispose();
            Stopped?.Invoke();
        }
    }

    /// <summary>The size the picture is drawn at on screen: scaled to fit with the shape kept, or its own size.</summary>
    public static (int W, int H) Fit(int srcW, int srcH, int dstW, int dstH, bool upscale)
    {
        if (!upscale) return (Math.Min(srcW, dstW), Math.Min(srcH, dstH));
        double s = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        return ((int)Math.Round(srcW * s), (int)Math.Round(srcH * s));
    }

    private IDXGISwapChain1 CreateSwapChain(OverlayWindow overlay, ScreenRect bounds)
    {
        using var dxgiDevice = _gpu.Device.QueryInterface<IDXGIDevice1>();
        dxgiDevice.MaximumFrameLatency = (uint)Math.Clamp(_settings.MaxFrameLatency, 1, 3);
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var swap = factory.CreateSwapChainForHwnd(_gpu.Device, overlay.Handle, new SwapChainDescription1
        {
            Width = (uint)bounds.Width, Height = (uint)bounds.Height, Format = GpuScaler.FrameFormat,
            SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput, BufferCount = 2,
            Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipDiscard, AlphaMode = AlphaMode.Ignore,
        });
        factory.MakeWindowAssociation(overlay.Handle, WindowAssociationFlags.IgnoreAll);   // no Alt+Enter full-screen toggle
        return swap;
    }

    private void ShowPicture(IDXGISwapChain1 swap, ID3D11Texture2D picture, ID3D11Texture2D? scaled, ID3D11Texture2D full, ScreenRect bounds)
    {
        var pd = picture.Description;
        var ctx = _gpu.Context;
        if (scaled is not null)
        {
            _gpu.Upscale(picture, scaled, _settings.Sharpness);
            var sd = scaled.Description;
            // Centre it. The bars around it stay black (the target is cleared once, when it is made, and only the middle is ever written).
            ctx.CopySubresourceRegion(full, 0, (uint)((bounds.Width - sd.Width) / 2), (uint)((bounds.Height - sd.Height) / 2), 0, scaled, 0, null);
        }
        else if (pd.Width == bounds.Width && pd.Height == bounds.Height)
        {
            if (_settings.Sharpness > 0 && _settings.Upscale) _gpu.Upscale(picture, full, _settings.Sharpness);
            else ctx.CopyResource(full, picture);
        }
        else ctx.CopySubresourceRegion(full, 0, (uint)((bounds.Width - pd.Width) / 2), (uint)((bounds.Height - pd.Height) / 2), 0, picture, 0, null);

        using var back = swap.GetBuffer<ID3D11Texture2D>(0);
        ctx.CopyResource(back, full);
        var r = swap.Present(_settings.VSync ? 1u : 0u, PresentFlags.None);
        if (r.Failure) throw new InvalidOperationException("Showing the picture failed: " + r);
    }
}
