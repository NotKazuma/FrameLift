using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace FrameLift.Scaler;

/// <summary>
/// The GPU work: upscale-and-sharpen, and build an in-between frame from two real ones. All of it is Direct3D 11 compute, so it runs on any GPU
/// from the last decade. Frames are 8-bit RGBA textures; the caller owns them.
/// </summary>
public sealed class GpuScaler : IDisposable
{
    public const Format FrameFormat = Format.R8G8B8A8_UNorm;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    /// <summary>True when no hardware GPU was available and Windows' software renderer is doing the work (very slow; tests only).</summary>
    public bool IsSoftware { get; }

    private readonly ID3D11ComputeShader _csUpscale, _csSharpen, _csLuma4, _csLuma1, _csMeCoarse, _csMeRefine, _csWarp;
    private readonly ID3D11SamplerState _linear;
    private readonly Dictionary<string, ID3D11Buffer> _cbuffers = new();

    // Intermediates, kept between frames and rebuilt only when the frame size changes.
    private int _w, _h;
    private ID3D11Texture2D? _lumaP4, _lumaN4, _lumaP1, _lumaN1, _mvCoarse, _mvFine, _scratch;
    private int _scratchW, _scratchH;

    /// <summary>Coarse search radius in quarter-size pixels: 8 covers about 64 px of full-size motion between two frames.</summary>
    public int SearchRadius { get; set; } = 8;
    /// <summary>Block-match error (per pixel, 0..1) above which the new frame falls back to a plain blend.</summary>
    public float ErrorLimit { get; set; } = 0.10f;
    /// <summary>Colour difference between the two warped samples above which a pixel falls back to a plain blend.</summary>
    public float DiffLimit { get; set; } = 0.22f;

    private GpuScaler(ID3D11Device device, ID3D11DeviceContext ctx, bool software)
    {
        Device = device; Context = ctx; IsSoftware = software;
        _csUpscale = Compile("CSUpscale"); _csSharpen = Compile("CSSharpen");
        _csLuma4 = Compile("CSLuma4"); _csLuma1 = Compile("CSLuma1");
        _csMeCoarse = Compile("CSMeCoarse"); _csMeRefine = Compile("CSMeRefine"); _csWarp = Compile("CSWarp");
        _linear = device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));
    }

    /// <summary>Makes a device on the given GPU (or the default one). Falls back to the software renderer only when <paramref name="allowSoftware"/> is set.</summary>
    public static GpuScaler Create(IDXGIAdapter? adapter = null, bool allowSoftware = false)
    {
        var levels = new[] { FeatureLevel.Level_11_0 };
        var r = D3D11.D3D11CreateDevice(adapter, adapter is null ? DriverType.Hardware : DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels,
            out ID3D11Device? dev, out _, out ID3D11DeviceContext? ctx);
        if (r.Success && dev is not null && ctx is not null) return new GpuScaler(dev, ctx, false);
        if (!allowSoftware) throw new InvalidOperationException("No Direct3D 11 graphics card is available.");
        r = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out dev, out _, out ctx);
        if (r.Failure || dev is null || ctx is null) throw new InvalidOperationException("Direct3D 11 is not available on this PC.");
        return new GpuScaler(dev, ctx, true);
    }

    private ID3D11ComputeShader Compile(string entry)
    {
        var r = Compiler.Compile(ScalerShaders.Source, entry, "FrameLiftScaler", "cs_5_0", out var blob, out var errors);
        if (r.Failure || blob is null)
            throw new InvalidOperationException($"Shader {entry} failed to compile: {errors?.AsString() ?? r.ToString()}");
        try { return Device.CreateComputeShader(blob.AsBytes()); }
        finally { blob.Dispose(); errors?.Dispose(); }
    }

    // ---- textures -------------------------------------------------------------------------------------

    /// <summary>A frame-format texture the shaders can read and write.</summary>
    public ID3D11Texture2D CreateFrame(int width, int height) => Device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = FrameFormat,
        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
        BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
    });

    private ID3D11Texture2D CreateData(int width, int height, Format format) => Device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = format,
        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
        BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
    });

    /// <summary>Uploads tightly packed RGBA bytes into a new frame texture. For tests and for building frames on the CPU.</summary>
    public ID3D11Texture2D UploadFrame(byte[] rgba, int width, int height)
    {
        var tex = CreateFrame(width, height);
        var h = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try { Context.UpdateSubresource(tex, 0u, (Vortice.Mathematics.Box?)null, h.AddrOfPinnedObject(), (uint)(width * 4), 0u); }
        finally { h.Free(); }
        return tex;
    }

    /// <summary>Overwrites an existing frame texture with tightly packed RGBA bytes.</summary>
    public void UploadInto(ID3D11Texture2D tex, byte[] rgba)
    {
        var d = tex.Description;
        var h = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try { Context.UpdateSubresource(tex, 0u, (Vortice.Mathematics.Box?)null, h.AddrOfPinnedObject(), d.Width * 4, 0u); }
        finally { h.Free(); }
    }

    /// <summary>A frame texture filled with opaque black. New GPU textures are not guaranteed to start empty.</summary>
    public ID3D11Texture2D CreateBlackFrame(int width, int height)
    {
        var black = new byte[width * height * 4];
        for (int i = 3; i < black.Length; i += 4) black[i] = 255;
        return UploadFrame(black, width, height);
    }

    /// <summary>Copies a frame texture back to the CPU as tightly packed RGBA bytes.</summary>
    public byte[] Download(ID3D11Texture2D tex)
    {
        var d = tex.Description;
        using var staging = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = d.Format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });
        Context.CopyResource(staging, tex);
        var map = Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var bytes = new byte[d.Width * d.Height * 4];
            for (int y = 0; y < d.Height; y++)
                Marshal.Copy(IntPtr.Add(map.DataPointer, (int)(y * map.RowPitch)), bytes, (int)(y * d.Width * 4), (int)(d.Width * 4));
            return bytes;
        }
        finally { Context.Unmap(staging, 0); }
    }

    // ---- constants and dispatch ------------------------------------------------------------------------

    private ID3D11Buffer Constants(string key, byte[] data)
    {
        if (!_cbuffers.TryGetValue(key, out var buf))
        {
            buf = Device.CreateBuffer(new BufferDescription((uint)((data.Length + 15) / 16 * 16), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
            _cbuffers[key] = buf;
        }
        var map = Context.Map(buf, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        Marshal.Copy(data, 0, map.DataPointer, data.Length);
        Context.Unmap(buf, 0);
        return buf;
    }

    private static byte[] Pack(params object[] values)
    {
        var ms = new MemoryStream();
        foreach (var v in values)
            ms.Write(v switch { int i => BitConverter.GetBytes(i), uint u => BitConverter.GetBytes(u), float f => BitConverter.GetBytes(f), _ => throw new ArgumentException("bad constant") });
        while (ms.Length % 16 != 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    private void Run(ID3D11ComputeShader cs, byte[] constants, string key, ID3D11Texture2D[] inputs, ID3D11Texture2D output, int threadsX, int threadsY, bool groupPerItem = false)
    {
        var srvs = inputs.Select(t => Device.CreateShaderResourceView(t)).ToArray();
        using var uav = Device.CreateUnorderedAccessView(output);
        try
        {
            Context.CSSetShader(cs);
            Context.CSSetConstantBuffer(0, Constants(key, constants));
            Context.CSSetSampler(0, _linear);
            Context.CSSetShaderResources(0, srvs);
            Context.CSSetUnorderedAccessView(0, uav);
            // Most passes use 8x8 threads per group over the image. The motion searches use one 64-thread group per block, so the counts are blocks.
            if (groupPerItem) Context.Dispatch((uint)threadsX, (uint)threadsY, 1u);
            else Context.Dispatch((uint)((threadsX + 7) / 8), (uint)((threadsY + 7) / 8), 1u);
        }
        finally
        {
            // Unbind, or the next pass cannot use these textures as the other kind of view.
            Context.CSSetShaderResources(0, new ID3D11ShaderResourceView?[srvs.Length]);
            Context.CSSetUnorderedAccessView(0, (ID3D11UnorderedAccessView?)null);
            foreach (var s in srvs) s.Dispose();
        }
    }

    // ---- upscale ---------------------------------------------------------------------------------------

    /// <summary>Scales <paramref name="src"/> up to the size of <paramref name="dst"/> and sharpens it. Sharpness is 0..1.</summary>
    public void Upscale(ID3D11Texture2D src, ID3D11Texture2D dst, float sharpness)
    {
        var s = src.Description; var d = dst.Description;
        // Same size, no sharpening, same pixel format: a plain copy. A different format (the desktop capture is BGRA) goes through the shader, which converts it.
        if (s.Width == d.Width && s.Height == d.Height && sharpness <= 0 && s.Format == d.Format) { Context.CopyResource(dst, src); return; }
        if (_scratch is null || _scratchW != (int)d.Width || _scratchH != (int)d.Height)
        {
            _scratch?.Dispose(); _scratch = CreateFrame((int)d.Width, (int)d.Height); _scratchW = (int)d.Width; _scratchH = (int)d.Height;
        }
        var cb = Pack((float)s.Width, (float)s.Height, (float)d.Width, (float)d.Height, sharpness, 0f, 0f, 0f);
        Run(_csUpscale, cb, "up", new[] { src }, sharpness > 0 ? _scratch : dst, (int)d.Width, (int)d.Height);
        if (sharpness > 0) Run(_csSharpen, cb, "up", new[] { _scratch }, dst, (int)d.Width, (int)d.Height);
    }

    // ---- frame generation ------------------------------------------------------------------------------

    private void EnsureMotionTextures(int w, int h)
    {
        if (_w == w && _h == h && _mvFine is not null) return;
        foreach (var t in new[] { _lumaP4, _lumaN4, _lumaP1, _lumaN1, _mvCoarse, _mvFine }) t?.Dispose();
        int w4 = (w + 3) / 4, h4 = (h + 3) / 4;
        _lumaP4 = CreateData(w4, h4, Format.R32_Float); _lumaN4 = CreateData(w4, h4, Format.R32_Float);
        _lumaP1 = CreateData(w, h, Format.R32_Float); _lumaN1 = CreateData(w, h, Format.R32_Float);
        _mvCoarse = CreateData((w4 + 7) / 8, (h4 + 7) / 8, Format.R16G16B16A16_Float);
        _mvFine = CreateData((w + 7) / 8, (h + 7) / 8, Format.R16G16B16A16_Float);
        _w = w; _h = h;
    }

    /// <summary>Finds the motion between two real frames of the same size. Call once per new real frame, then <see cref="Warp"/> as often as needed.</summary>
    public void EstimateMotion(ID3D11Texture2D prev, ID3D11Texture2D next)
    {
        var d = prev.Description;
        int w = (int)d.Width, h = (int)d.Height;
        EnsureMotionTextures(w, h);
        int w4 = (w + 3) / 4, h4 = (h + 3) / 4;
        int cbx = (w4 + 7) / 8, cby = (h4 + 7) / 8, fbx = (w + 7) / 8, fby = (h + 7) / 8;

        // Luma at quarter size and full size, for both frames.
        foreach (var (frame, l4, l1) in new[] { (prev, _lumaP4!, _lumaP1!), (next, _lumaN4!, _lumaN1!) })
        {
            Run(_csLuma4, Pack((uint)w, (uint)h, (uint)w4, (uint)h4, 0u, 0u, 0, 0, 0f, 0f, 0f, 0f), "me", new[] { frame }, l4, w4, h4);
            Run(_csLuma1, Pack((uint)w, (uint)h, (uint)w, (uint)h, 0u, 0u, 0, 0, 0f, 0f, 0f, 0f), "me", new[] { frame }, l1, w, h);
        }
        // Coarse: wide search at quarter size. Blocks are 8x8 of that, so 32x32 pixels of the real frame.
        Run(_csMeCoarse, Pack((uint)w4, (uint)h4, (uint)cbx, (uint)cby, (uint)cbx, (uint)cby, SearchRadius, 4, 0.25f, 0f, 0f, 0f), "me",
            new[] { _lumaP4!, _lumaN4! }, _mvCoarse!, cbx, cby, groupPerItem: true);
        // Fine: 8x8 blocks of the real frame, refined around the coarse vector.
        Run(_csMeRefine, Pack((uint)w, (uint)h, (uint)cbx, (uint)cby, (uint)fbx, (uint)fby, 0, 4, 0.05f, 0f, 0f, 0f), "me",
            new[] { _lumaP1!, _lumaN1!, _mvCoarse! }, _mvFine!, fbx, fby, groupPerItem: true);
    }

    private ID3D11Query? _idle;

    /// <summary>Blocks until the GPU has finished everything sent so far. For timing and tests; the live path never waits.</summary>
    public void WaitIdle()
    {
        _idle ??= Device.CreateQuery(new QueryDescription(QueryType.Event, QueryFlags.None));
        Context.End(_idle);
        Context.Flush();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // S_OK means finished; S_FALSE ("not yet") also counts as success to the Result type, so compare the raw code.
        while (Context.GetData(_idle, IntPtr.Zero, 0u, AsyncGetDataFlags.None).Code != 0 && sw.ElapsedMilliseconds < 5000) Thread.SpinWait(50);
    }

    /// <summary>The motion found by the last <see cref="EstimateMotion"/>, one (dx, dy, error) per 8x8 block, for diagnostics and tests.</summary>
    public (float Dx, float Dy, float Err)[,] ReadMotion()
    {
        if (_mvFine is null) throw new InvalidOperationException("No motion estimated yet.");
        var d = _mvFine.Description;
        using var staging = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = d.Format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });
        Context.CopyResource(staging, _mvFine);
        var map = Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var r = new (float, float, float)[d.Width, d.Height];
            for (int y = 0; y < d.Height; y++)
            {
                var row = new byte[d.Width * 8];
                Marshal.Copy(IntPtr.Add(map.DataPointer, (int)(y * map.RowPitch)), row, 0, row.Length);
                for (int x = 0; x < d.Width; x++)
                    r[x, y] = ((float)BitConverter.ToHalf(row, x * 8), (float)BitConverter.ToHalf(row, x * 8 + 2), (float)BitConverter.ToHalf(row, x * 8 + 4));
            }
            return r;
        }
        finally { Context.Unmap(staging, 0); }
    }

    /// <summary>Builds the frame at time <paramref name="t"/> between the two frames last given to <see cref="EstimateMotion"/> (0 is prev, 1 is next).</summary>
    public void Warp(ID3D11Texture2D prev, ID3D11Texture2D next, ID3D11Texture2D dst, float t)
    {
        var d = dst.Description;
        int w = (int)d.Width, h = (int)d.Height;
        if (_mvFine is null || _w != w || _h != h) throw new InvalidOperationException("Call EstimateMotion for these frames first.");
        int fbx = (w + 7) / 8, fby = (h + 7) / 8;
        Run(_csWarp, Pack((uint)w, (uint)h, (uint)fbx, (uint)fby, Math.Clamp(t, 0f, 1f), ErrorLimit, DiffLimit, 0f), "warp",
            new[] { prev, next, _mvFine }, dst, w, h);
    }

    public void Dispose()
    {
        foreach (var t in new[] { _lumaP4, _lumaN4, _lumaP1, _lumaN1, _mvCoarse, _mvFine, _scratch }) t?.Dispose();
        foreach (var b in _cbuffers.Values) b.Dispose();
        _linear.Dispose();
        foreach (var c in new[] { _csUpscale, _csSharpen, _csLuma4, _csLuma1, _csMeCoarse, _csMeRefine, _csWarp }) c.Dispose();
        Context.Dispose(); Device.Dispose();
    }
}
