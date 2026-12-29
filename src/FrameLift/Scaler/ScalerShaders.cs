namespace FrameLift.Scaler;

/// <summary>
/// HLSL compute shaders (shader model 5.0, which every Direct3D 11 GPU runs).
///
/// Upscaling is bicubic (Catmull-Rom, nine taps) followed by a contrast-adaptive sharpen. The sharpen follows the published idea behind AMD
/// FidelityFX CAS (MIT licence): sharpen less where the neighbourhood already has strong contrast, so edges do not ring. This code is written
/// from that idea, not copied.
///
/// Frame generation estimates motion between two real frames, then builds the frame in between. Motion is found on a block grid, coarse
/// first (a quarter-size copy, wide search) and then refined at full size. Blocks are matched symmetrically around the frame being built: the
/// block at x in the new frame is compared as P(x - d) against N(x + d), so every pixel of the new frame has a vector and nothing is left as a hole.
/// Where the match is poor, or the two warped samples disagree, the shader falls back to a plain blend of the two real frames. A blend looks
/// soft, but it never tears or smears, so a wrong guess costs a little sharpness instead of an artefact.
/// </summary>
internal static class ScalerShaders
{
    public const string Source = """
        SamplerState Lin : register(s0);

        // ---------------------------------------------------------------- upscale ----
        Texture2D<float4> UpSrc : register(t0);
        RWTexture2D<float4> UpDst : register(u0);
        cbuffer UpParams : register(b0) { float2 SrcSize; float2 DstSize; float Sharp; float3 _p0; };

        float4 CatmullRom(float2 uv, float2 texSize)
        {
            float2 samplePos = uv * texSize;
            float2 texPos1 = floor(samplePos - 0.5) + 0.5;
            float2 f = samplePos - texPos1;
            float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
            float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
            float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
            float2 w3 = f * f * (-0.5 + 0.5 * f);
            float2 w12 = w1 + w2;
            float2 off12 = w2 / w12;
            float2 p0 = (texPos1 - 1.0) / texSize;
            float2 p3 = (texPos1 + 2.0) / texSize;
            float2 p12 = (texPos1 + off12) / texSize;
            float4 r = 0;
            r += UpSrc.SampleLevel(Lin, float2(p0.x,  p0.y),  0) * w0.x  * w0.y;
            r += UpSrc.SampleLevel(Lin, float2(p12.x, p0.y),  0) * w12.x * w0.y;
            r += UpSrc.SampleLevel(Lin, float2(p3.x,  p0.y),  0) * w3.x  * w0.y;
            r += UpSrc.SampleLevel(Lin, float2(p0.x,  p12.y), 0) * w0.x  * w12.y;
            r += UpSrc.SampleLevel(Lin, float2(p12.x, p12.y), 0) * w12.x * w12.y;
            r += UpSrc.SampleLevel(Lin, float2(p3.x,  p12.y), 0) * w3.x  * w12.y;
            r += UpSrc.SampleLevel(Lin, float2(p0.x,  p3.y),  0) * w0.x  * w3.y;
            r += UpSrc.SampleLevel(Lin, float2(p12.x, p3.y),  0) * w12.x * w3.y;
            r += UpSrc.SampleLevel(Lin, float2(p3.x,  p3.y),  0) * w3.x  * w3.y;
            return r;
        }

        [numthreads(8, 8, 1)]
        void CSUpscale(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= (uint)DstSize.x || id.y >= (uint)DstSize.y) return;
            float2 uv = (id.xy + 0.5) / DstSize;
            float4 c = CatmullRom(uv, SrcSize);
            UpDst[id.xy] = float4(saturate(c.rgb), 1);
        }

        // Contrast-adaptive sharpen: reads UpSrc (already at output size), writes UpDst.
        [numthreads(8, 8, 1)]
        void CSSharpen(uint3 id : SV_DispatchThreadID)
        {
            uint2 size = (uint2)DstSize;
            if (id.x >= size.x || id.y >= size.y) return;
            int2 p = (int2)id.xy;
            int2 hi = (int2)size - 1;
            float3 c = UpSrc[p].rgb;
            float3 n = UpSrc[clamp(p + int2(0, -1), 0, hi)].rgb;
            float3 s = UpSrc[clamp(p + int2(0,  1), 0, hi)].rgb;
            float3 e = UpSrc[clamp(p + int2( 1, 0), 0, hi)].rgb;
            float3 w = UpSrc[clamp(p + int2(-1, 0), 0, hi)].rgb;
            float3 mn = min(c, min(min(n, s), min(e, w)));
            float3 mx = max(c, max(max(n, s), max(e, w)));
            // Headroom to the nearest limit, relative to the peak: little headroom means strong contrast already, so sharpen less.
            float3 amp = sqrt(saturate(min(mn, 1.0 - mx) / max(mx, 1e-5)));
            float peak = lerp(-1.0 / 8.0, -1.0 / 5.0, saturate(Sharp));
            float3 k = amp * peak;
            float3 outc = (c + (n + s + e + w) * k) / (1.0 + 4.0 * k);
            UpDst[id.xy] = float4(saturate(outc), 1);
        }

        // ---------------------------------------------------------- motion estimation ----
        Texture2D<float4> FrameP : register(t0);
        Texture2D<float4> FrameN : register(t1);
        Texture2D<float> LumaP : register(t0);
        Texture2D<float> LumaN : register(t1);
        Texture2D<float4> MvIn : register(t2);
        RWTexture2D<float> LumaOut : register(u0);
        RWTexture2D<float4> MvOut : register(u0);
        cbuffer MeParams : register(b0) { uint2 SrcDim; uint2 DstDim; uint2 Blocks; int Radius; int Scale; float Lambda; float3 _p1; };

        float Luma(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }

        // Luma at 1/4 size, from an 8x8 box centred on each 4x4 cell. The box is wider than the step on purpose: it low-passes the picture before
        // it is shrunk, so fine repeating detail cannot alias into a false match at the coarse level.
        [numthreads(8, 8, 1)]
        void CSLuma4(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= DstDim.x || id.y >= DstDim.y) return;
            float acc = 0;
            int2 hi = (int2)SrcDim - 1;
            [unroll] for (int y = 0; y < 8; ++y)
                [unroll] for (int x = 0; x < 8; ++x)
                    acc += Luma(FrameP[clamp((int2)id.xy * 4 + int2(x - 2, y - 2), 0, hi)].rgb);
            LumaOut[id.xy] = acc / 64.0;
        }

        // Luma at full size.
        [numthreads(8, 8, 1)]
        void CSLuma1(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= DstDim.x || id.y >= DstDim.y) return;
            LumaOut[id.xy] = Luma(FrameP[id.xy].rgb);
        }

        // One thread group (64 threads) per block. The candidates are spread across the threads and the best is picked by a tree reduction,
        // so the whole GPU works on the search instead of one thread per block doing it alone.
        groupshared float gCost[64];
        groupshared float gSad[64];
        groupshared float2 gD[64];

        void ReduceBest(uint tid)
        {
            GroupMemoryBarrierWithGroupSync();
            [unroll] for (uint s = 32; s > 0; s >>= 1)
            {
                if (tid < s && gCost[tid + s] < gCost[tid]) { gCost[tid] = gCost[tid + s]; gSad[tid] = gSad[tid + s]; gD[tid] = gD[tid + s]; }
                GroupMemoryBarrierWithGroupSync();
            }
        }

        // Coarse search on the quarter-size luma. MvOut = (dx, dy, error per pixel, 0), in quarter-size pixels.
        [numthreads(64, 1, 1)]
        void CSMeCoarse(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
        {
            if (gid.x >= Blocks.x || gid.y >= Blocks.y) return;   // uniform per group, so it is safe before the barriers
            int2 origin = (int2)gid.xy * 8;
            int2 hi = (int2)SrcDim - 1;
            int side = 2 * Radius + 1, total = side * side;
            float best = 1e30, bestSad = 0;
            float2 bestD = 0;
            for (int c = (int)tid; c < total; c += 64)
            {
                int2 d = int2(c % side - Radius, c / side - Radius);
                float sad = 0;
                for (int y = 0; y < 8; ++y)
                for (int x = 0; x < 8; ++x)
                {
                    int2 p = origin + int2(x, y);
                    sad += abs(LumaP[clamp(p - d, 0, hi)] - LumaN[clamp(p + d, 0, hi)]);
                }
                float cost = sad + Lambda * (abs(d.x) + abs(d.y));   // prefer small motion when matches tie
                if (cost < best) { best = cost; bestSad = sad; bestD = (float2)d; }
            }
            gCost[tid] = best; gSad[tid] = bestSad; gD[tid] = bestD;
            ReduceBest(tid);
            if (tid == 0) MvOut[gid.xy] = float4(gD[0], gSad[0] / 64.0, 0);
        }
        // Match cost of one 8x8 block (sampled on a 4x4 grid) for half-motion d: P read at x - d, N read at x + d.
        float BlockSad(float2 origin, float2 d, float2 size)
        {
            float sad = 0;
            [unroll] for (int y = 0; y < 4; ++y)
            [unroll] for (int x = 0; x < 4; ++x)
            {
                float2 p = origin + float2(x * 2 + 1, y * 2 + 1);
                sad += abs(LumaP.SampleLevel(Lin, (p - d) / size, 0) - LumaN.SampleLevel(Lin, (p + d) / size, 0));
            }
            return sad;
        }

        // Refinement at full size, one 64-thread group per 8x8 block. The coarse vector can be off by up to a coarse pixel (4 px), so first search
        // whole pixels +-4 around it (and zero motion), then half-pixel steps around the winner.
        [numthreads(64, 1, 1)]
        void CSMeRefine(uint3 gid : SV_GroupID, uint tid : SV_GroupIndex)
        {
            if (gid.x >= Blocks.x || gid.y >= Blocks.y) return;
            float2 size = (float2)SrcDim;
            float2 origin = (float2)((int2)gid.xy * 8);
            // The coarse grid has one block per 32x32 full-size pixels.
            int2 cb = clamp((int2)(origin + 4) / 32, 0, (int2)DstDim - 1);
            float2 init = MvIn[cb].xy * (float)Scale;

            // Stage A: candidate 0 is zero motion (no distance penalty), 1..81 are whole-pixel steps around the coarse vector.
            float best = 1e30, bestSad = 0;
            float2 bestD = 0;
            for (uint c = tid; c < 82; c += 64)
            {
                float2 d = c == 0 ? float2(0, 0) : init + float2((float)((c - 1) % 9) - 4.0, (float)((c - 1) / 9) - 4.0);
                float sad = BlockSad(origin, d, size);
                float cost = c == 0 ? sad : sad + Lambda * (abs(d.x) + abs(d.y));
                if (cost < best) { best = cost; bestSad = sad; bestD = d; }
            }
            gCost[tid] = best; gSad[tid] = bestSad; gD[tid] = bestD;
            ReduceBest(tid);
            float2 center = gD[0];
            float centerCost = gCost[0], centerSad = gSad[0];
            GroupMemoryBarrierWithGroupSync();

            // Stage B: half-pixel steps around the winner. Thread 24 stands for "keep the winner as it is".
            best = 1e30; bestSad = 0; bestD = 0;
            if (tid < 24)
            {
                int k = (int)tid; if (k >= 12) k++;               // skip the centre of the 5x5 grid
                float2 d = center + float2((float)(k % 5) - 2.0, (float)(k / 5) - 2.0) * 0.5;
                float sad = BlockSad(origin, d, size);
                best = sad + Lambda * (abs(d.x) + abs(d.y)); bestSad = sad; bestD = d;
            }
            else if (tid == 24) { best = centerCost; bestSad = centerSad; bestD = center; }
            gCost[tid] = best; gSad[tid] = bestSad; gD[tid] = bestD;
            ReduceBest(tid);
            if (tid == 0) MvOut[gid.xy] = float4(gD[0], gSad[0] / 16.0, 0);
        }
        // ---------------------------------------------------------------- build the new frame ----
        Texture2D<float4> WarpP : register(t0);
        Texture2D<float4> WarpN : register(t1);
        Texture2D<float4> WarpMv : register(t2);
        RWTexture2D<float4> WarpOut : register(u0);
        cbuffer WarpParams : register(b0) { uint2 WSize; uint2 WBlocks; float T; float ErrMax; float DiffMax; float _p2; };

        [numthreads(8, 8, 1)]
        void CSWarp(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= WSize.x || id.y >= WSize.y) return;
            float2 size = (float2)WSize;
            float2 pos = (float2)id.xy + 0.5;
            // Vectors live at block centres; blend the four nearest so motion changes smoothly across block edges.
            float2 g = (pos - 4.0) / 8.0;
            int2 b0 = (int2)floor(g);
            float2 f = g - (float2)b0;
            int2 hi = (int2)WBlocks - 1;
            float4 m00 = WarpMv[clamp(b0 + int2(0, 0), 0, hi)];
            float4 m10 = WarpMv[clamp(b0 + int2(1, 0), 0, hi)];
            float4 m01 = WarpMv[clamp(b0 + int2(0, 1), 0, hi)];
            float4 m11 = WarpMv[clamp(b0 + int2(1, 1), 0, hi)];
            float4 m = lerp(lerp(m00, m10, f.x), lerp(m01, m11, f.x), f.y);
            float2 d = m.xy;                // half of the motion between the two real frames
            float err = m.z;

            // New-frame time T in [0,1]: 0 is frame P, 1 is frame N. Full motion is 2d, so P is read T*2d back and N is read (1-T)*2d ahead.
            float3 cp = WarpP.SampleLevel(Lin, (pos - 2.0 * T * d) / size, 0).rgb;
            float3 cn = WarpN.SampleLevel(Lin, (pos + 2.0 * (1.0 - T) * d) / size, 0).rgb;
            float3 warped = lerp(cp, cn, T);
            float3 plain = lerp(WarpP[id.xy].rgb, WarpN[id.xy].rgb, T);

            float diff = dot(abs(cp - cn), float3(1, 1, 1) / 3.0);
            float conf = saturate(1.0 - err / ErrMax) * saturate(1.0 - diff / DiffMax);
            WarpOut[id.xy] = float4(lerp(plain, warped, conf), 1);
        }
        """;
}
