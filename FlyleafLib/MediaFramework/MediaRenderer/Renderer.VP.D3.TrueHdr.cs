using System.Runtime.InteropServices;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using ID3D11Device      = Vortice.Direct3D11.ID3D11Device;
using ID3D11Texture2D   = Vortice.Direct3D11.ID3D11Texture2D;
using ID3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;

namespace FlyleafLib.MediaFramework.MediaRenderer;

public unsafe partial class Renderer
{
    /// <summary>NVIDIA RTX TrueHDR D3D11VP extension GUID (aligned with mpv/video/filter/vf_d3d11vpp.c).</summary>
    static readonly Guid NVIDIA_TRUE_HDR_INTERFACE_GUID =
        new(0xfdd62bb4, 0x620b, 0x4fd7, 0x9a, 0xb3, 0x1e, 0x59, 0xd0, 0xd5, 0x44, 0xb3);

    [StructLayout(LayoutKind.Sequential)]
    struct TrueHdrNvidiaParams
    {
        public uint Version;
        public uint Method;
        public uint Enable; // bit 0 controls enable; upper 31 bits must remain 0
    }

    static readonly TrueHdrNvidiaParams TrueHdrEnabledParams  = new() { Version = 4, Method = 3, Enable = 1 };
    static readonly TrueHdrNvidiaParams TrueHdrDisabledParams = new() { Version = 4, Method = 3, Enable = 0 };
    static readonly VideoColor TrueHdrBlackVideoColor = new() { Rgba = new() { R = 0, G = 0, B = 0, A = 1 } };
    static readonly Color4 TrueHdrBlackColor4 = new(0, 0, 0, 1);

    bool trueHdrNvidiaAvailable;
    bool trueHdrFaulted;

    public bool TrueHDR { get; private set; }
    public bool SupportsNvidiaTrueHDR =>
        !Disposed && vp != null && GPUAdapter?.Vendor == GPUVendor.Nvidia && trueHdrNvidiaAvailable;

    D3TrueHdrSurface            trueHdrSurface;
    ID3D11VertexShader          trueHdrVS;
    ID3D11PixelShader           trueHdrPS;
    ID3D11SamplerState          trueHdrSampler;

    // Self-contained full-screen triangle VS (SV_VertexID, zero vertex buffers / input layout)
    static ReadOnlySpan<byte> TrueHdrVS => """
        struct VSOut {
            float4 pos : SV_POSITION;
            float2 uv  : TEXCOORD0;
        };
        VSOut main(uint id : SV_VertexID) {
            VSOut o;
            o.uv  = float2((id << 1) & 2, id & 2);
            o.pos = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            return o;
        }
        """u8;

    // PQ (ST 2084) BT.2020 -> linear nits -> BT.709 (ITU-R BT.2087) -> / 80.0 linear FP16 scRGB
    static ReadOnlySpan<byte> TrueHdrPQToScRgbPS => """
        Texture2D<float4> PqTex : register(t0);
        SamplerState Samp : register(s0);

        struct PSIn {
            float4 pos : SV_POSITION;
            float2 uv  : TEXCOORD0;
        };

        float3 PqEotfToNits(float3 pq) {
            const float m1 = 2610.0 / 16384.0;
            const float m2 = (2523.0 / 4096.0) * 128.0;
            const float c1 = 3424.0 / 4096.0;
            const float c2 = (2413.0 / 4096.0) * 32.0;
            const float c3 = (2392.0 / 4096.0) * 32.0;

            float3 p = pow(saturate(pq), 1.0 / m2);
            float3 num = max(p - c1, 0.0);
            float3 den = max(c2 - c3 * p, 1e-6);
            return pow(max(num / den, 0.0), 1.0 / m1) * 10000.0;
        }

        float3 Bt2020ToBt709(float3 c) {
            return float3(
                 1.6604910 * c.r - 0.5876411 * c.g - 0.0728499 * c.b,
                -0.1245505 * c.r + 1.1328999 * c.g - 0.0083494 * c.b,
                -0.0181508 * c.r - 0.1005789 * c.g + 1.1187297 * c.b
            );
        }

        float4 main(PSIn input) : SV_TARGET {
            float3 pq = PqTex.Sample(Samp, input.uv).rgb;
            float3 nits2020 = PqEotfToNits(pq);
            float3 nits709  = Bt2020ToBt709(nits2020);
            return float4(nits709 / 80.0, 1.0);
        }
        """u8;

    internal sealed class D3TrueHdrSurface : IDisposable
    {
        public uint Width { get; }
        public uint Height { get; }
        public ID3D11Texture2D Texture { get; }
        public ID3D11VideoProcessorOutputView VPOV { get; }
        public ID3D11RenderTargetView RTV { get; }
        public ID3D11ShaderResourceView SRV { get; }

        public D3TrueHdrSurface(ID3D11Device device, ID3D11VideoDevice vd, ID3D11VideoProcessorEnumerator ve, uint width, uint height)
        {
            Width = width;
            Height = height;
            try
            {
                Texture = device.CreateTexture2D(new Texture2DDescription
                {
                    Usage = ResourceUsage.Default,
                    Format = Format.R10G10B10A2_UNorm,
                    Width = width,
                    Height = height,
                    ArraySize = 1,
                    MipLevels = 1,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    SampleDescription = new(1, 0),
                });
                RTV = device.CreateRenderTargetView(Texture);
                SRV = device.CreateShaderResourceView(Texture);
                VPOV = vd.CreateVideoProcessorOutputView(Texture, ve, new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            VPOV?.Dispose();
            SRV?.Dispose();
            RTV?.Dispose();
            Texture?.Dispose();
        }
    }

    internal bool IsTrueHdrEligibleForInput() =>
        ucfg.AllowHDRSwapchain &&
        ucfg.TrueHDR &&
        trueHdrNvidiaAvailable &&
        !trueHdrFaulted &&
        displayHDREnabled &&
        scfg != null &&
        scfg.HDRFormat == HDRFormat.None &&
        !FLDoviSupported() &&
        scfg.ColorSpace != ColorSpace.BT2020 &&
        scfg.ColorType == ColorType.YUV;

    internal void UpdateTrueHDR()
    {
        trueHdrFaulted = false;
        VPSwitchCheck(VPRequestType.UpdateSwapChain | VPRequestType.ReConfigVP);
    }

    bool TryEnableTrueHdrD3()
    {
        if (vc == null || vp == null || gpuAdapter?.Vendor != GPUVendor.Nvidia || !trueHdrNvidiaAvailable || trueHdrFaulted)
            return false;

        try
        {
            var enable = TrueHdrEnabledParams;
            var hr = vc.VideoProcessorSetStreamExtension(
                vp, 0, NVIDIA_TRUE_HDR_INTERFACE_GUID, (uint)sizeof(TrueHdrNvidiaParams), (nint)(&enable));
            if (hr.Failure)
            {
                Log.Warn($"[TrueHDR] VideoProcessorSetStreamExtension failed (0x{hr.Code:X8}); falling back to SDR D3D11VP.");
                trueHdrFaulted = true;
                DisableTrueHdrD3();
                return false;
            }

            using var vc1 = vc.QueryInterfaceOrNull<ID3D11VideoContext1>();
            if (vc1 == null)
            {
                Log.Warn("[TrueHDR] ID3D11VideoContext1 unavailable; falling back to SDR D3D11VP.");
                trueHdrFaulted = true;
                DisableTrueHdrD3();
                return false;
            }

            vc1.VideoProcessorSetOutputColorSpace1(vp, ColorSpaceType.RgbFullG2084NoneP2020);
            vc.VideoProcessorSetOutputBackgroundColor(vp, false, TrueHdrBlackVideoColor);
            if (!TrueHDR)
            {
                TrueHDR = true;
                RaiseUI(nameof(TrueHDR));
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[TrueHDR] Enable failed ({ex.Message}); falling back to SDR D3D11VP.");
            trueHdrFaulted = true;
            DisableTrueHdrD3();
            return false;
        }
    }

    void DisableTrueHdrD3()
    {
        if (TrueHDR)
        {
            TrueHDR = false;
            RaiseUI(nameof(TrueHDR));
        }

        trueHdrSurface?.Dispose();
        trueHdrSurface = null;
        DisposeSecondaryTrueHdrSurfaces();

        try
        {
            if (vc != null && vp != null && gpuAdapter?.Vendor == GPUVendor.Nvidia && trueHdrNvidiaAvailable)
            {
                var disable = TrueHdrDisabledParams;
                vc.VideoProcessorSetStreamExtension(
                    vp, 0, NVIDIA_TRUE_HDR_INTERFACE_GUID, (uint)sizeof(TrueHdrNvidiaParams), (nint)(&disable));
            }
            using var vc1 = vc?.QueryInterfaceOrNull<ID3D11VideoContext1>();
            if (vc1 != null && vp != null)
                vc1.VideoProcessorSetOutputColorSpace1(vp, ColorSpaceType.RgbFullG22NoneP709);
            else if (vc != null && vp != null)
                vc.VideoProcessorSetOutputColorSpace(vp, d3ColorOut);
            if (vc != null && vp != null)
                vc.VideoProcessorSetOutputBackgroundColor(vp, false, ucfg.d3BackColor);
        }
        catch { }
    }

    void DisposeSecondaryTrueHdrSurfaces()
    {
        lock (lockRenderLoops)
        {
            foreach (var output in outputs)
            {
                output.Chain.TrueHdrSurface?.Dispose();
                output.Chain.TrueHdrSurface = null;
            }
        }
    }

    bool SetTrueHdrOutputState(bool enabled)
    {
        if (vc == null || vp == null)
            return false;

        try
        {
            if (gpuAdapter?.Vendor == GPUVendor.Nvidia && trueHdrNvidiaAvailable)
            {
                var param = enabled ? TrueHdrEnabledParams : TrueHdrDisabledParams;
                var hr = vc.VideoProcessorSetStreamExtension(
                    vp, 0, NVIDIA_TRUE_HDR_INTERFACE_GUID, (uint)sizeof(TrueHdrNvidiaParams), (nint)(&param));
                if (hr.Failure)
                    return false;
            }
            else if (enabled)
                return false;

            using var vc1 = vc.QueryInterfaceOrNull<ID3D11VideoContext1>();
            if (vc1 != null)
                vc1.VideoProcessorSetOutputColorSpace1(vp, enabled ? ColorSpaceType.RgbFullG2084NoneP2020 : ColorSpaceType.RgbFullG22NoneP709);
            else if (!enabled)
                vc.VideoProcessorSetOutputColorSpace(vp, d3ColorOut);
            else
                return false;

            vc.VideoProcessorSetOutputBackgroundColor(vp, false, enabled ? TrueHdrBlackVideoColor : ucfg.d3BackColor);
            return true;
        }
        catch
        {
            return false;
        }
    }

    bool EnsureTrueHdrResources(uint width, uint height, ref D3TrueHdrSurface surface)
    {
        if (width == 0 || height == 0 || device == null || vd == null || ve == null)
            return false;

        if (trueHdrVS == null)
        {
            using var vsBlob = ShaderCompiler.Compile(TrueHdrVS, isPS: false);
            trueHdrVS = device.CreateVertexShader(vsBlob);
        }
        if (trueHdrPS == null)
        {
            using var psBlob = ShaderCompiler.Compile(TrueHdrPQToScRgbPS, isPS: true);
            trueHdrPS = device.CreatePixelShader(psBlob);
        }
        if (trueHdrSampler == null)
        {
            trueHdrSampler = device.CreateSamplerState(new SamplerDescription(
                Filter.MinMagMipLinear,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp));
        }
        if (surface == null || surface.Width != width || surface.Height != height)
        {
            surface?.Dispose();
            surface = null;
            surface = new D3TrueHdrSurface(device, vd, ve, width, height);
        }
        return true;
    }

    bool TryRenderTrueHdrBridge(ID3D11RenderTargetView dstRtv, uint width, uint height)
        => TryRenderTrueHdrBridge(dstRtv, width, height, d3PaddingBlit, ref d3Padding, ref trueHdrSurface);

    bool TryRenderTrueHdrBridge(
        ID3D11RenderTargetView dstRtv,
        uint width,
        uint height,
        D3PaddingBlit? padding,
        ref D3PaddingSurface paddingCache,
        ref D3TrueHdrSurface surface)
    {
        try
        {
            if (!EnsureTrueHdrResources(width, height, ref surface))
            {
                Log.Warn("[TrueHDR] Unable to allocate PQ10->scRGB bridge resources; falling back to SDR D3D11VP.");
                trueHdrFaulted = true;
                DisableTrueHdrD3();
                return false;
            }

            // Keep the intermediate PQ10 surface letterbox/padding pure black so non-black BackColor is never fed into PqEotfToNits.
            vc.VideoProcessorSetOutputBackgroundColor(vp, false, TrueHdrBlackVideoColor);
            if (padding is { } region)
            {
                Format format = surface.Texture.Description.Format;
                if (paddingCache.Texture?.Description is not { } desc || desc.Width != region.Width ||
                    desc.Height != region.Height || desc.Format != format)
                {
                    paddingCache.Dispose();
                    var padded = device.CreateTexture2D(format, region.Width, region.Height, bindFlags: BindFlags.RenderTarget);
                    try { paddingCache.Output = vd.CreateVideoProcessorOutputView(padded, ve, vpovd); }
                    catch { padded.Dispose(); throw; }
                    paddingCache.Texture = padded;
                }

                vc.VideoProcessorBlt(vp, paddingCache.Output, 0, 1, vpsa).CheckError();
                context.ClearRenderTargetView(surface.RTV, TrueHdrBlackColor4);
                context.CopySubresourceRegion(surface.Texture, 0, region.X, region.Y, 0, paddingCache.Texture, 0, region.ReadRegion);
            }
            else
            {
                context.ClearRenderTargetView(surface.RTV, TrueHdrBlackColor4);
                D3Blt(surface.VPOV, surface.Texture, surface.RTV, null, ref paddingCache, throwOnError: true);
            }

            context.OMSetRenderTargets(dstRtv);
            context.OMSetBlendState(null);
            context.RSSetState(null);
            context.RSSetViewport(0, 0, width, height);
            context.IASetInputLayout(null);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.VSSetShader(trueHdrVS);
            context.PSSetShader(trueHdrPS);
            context.PSSetShaderResource(0, surface.SRV);
            context.PSSetSampler(0, trueHdrSampler);
            context.Draw(3, 0);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[TrueHDR] PQ10->scRGB bridge failed ({ex.Message}); falling back to SDR D3D11VP.");
            trueHdrFaulted = true;
            DisableTrueHdrD3();
            return false;
        }
        finally
        {
            // Unbind SRV and restore shared Flyleaf immediate-context state on both success and failure
            try
            {
                context.PSSetShaderResource(0, null);
                context.PSSetShader(null);
                context.VSSetShader(vsMain);
                context.IASetInputLayout(inputLayout);
                context.PSSetSampler(0, samplerLinear);
                context.RSSetViewport(Viewport);
                context.OMSetRenderTargets(dstRtv);
            }
            catch { }
        }
    }

    void DisposeTrueHdrD3()
    {
        if (TrueHDR)
        {
            TrueHDR = false;
            RaiseUI(nameof(TrueHDR));
        }
        trueHdrFaulted = false;
        trueHdrSurface?.Dispose(); trueHdrSurface = null;
        DisposeSecondaryTrueHdrSurfaces();
        trueHdrSampler?.Dispose(); trueHdrSampler = null;
        trueHdrPS?.Dispose();      trueHdrPS = null;
        trueHdrVS?.Dispose();      trueHdrVS = null;
    }
}
