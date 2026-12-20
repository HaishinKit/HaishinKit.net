using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

public sealed partial class DxgiP010Frame
{
    internal static DxgiP010Frame Compose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
    {
        if (!DxgiVideoDevice.CanBlend(width, height, layers, hlg: true))
            throw new NotSupportedException("DXGI HLG composition requires even NV12 or P010 layers on one device.");
        if (layers[^1] is { Frame: DxgiP010Frame top, X: 0, Y: 0, Opacity: 255, HasMask: false } last &&
            last.DrawWidth == width && last.DrawHeight == height && top.Width == width && top.Height == height)
            return top.Retain();
        return ((DxgiVideoFrame)layers[0].Frame).Owner.CompositeHlg(width, height, layers);
    }
}

public sealed unsafe partial class DxgiVideoDevice
{
    internal DxgiP010Frame CompositeHlg(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            unpacker ??= new DxgiNv12Unpacker(device.Pointer);
            hlgBlend ??= new DxgiBlend(device.Pointer, hlg: true);
            var output = AllocateEncoderTexture(width, height, TextureP010, UnorderedAccessBind);
            try
            {
                hlgBlend.Draw(this, unpacker, width, height, layers, 0, output.Pointer);
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context.Pointer, 111))(context.Pointer);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(device.Pointer, 39))(device.Pointer));
                return new DxgiP010Frame(this, output, width, height);
            }
            catch { output.Dispose(); throw; }
        }
    }

    private sealed partial class DxgiBlend
    {
        private ComObject? writeLuma, writeChroma;

        // Keep unquantized display light between layers, as in P010HlgCompositor.
        // R32_UINT supports typed UAV loads on shader model 5.0. The four quadrants
        // hold float bits for R, G and B and a temporary packed chroma plane.
        private const string HlgShader = Common + """
            RWTexture2D<uint> OutputY : register(u1);
            RWTexture2D<uint2> OutputUV : register(u2);
            static const float3 BT2020 = float3(0.2627, 0.6780, 0.0593);
            static const float A = 0.17883277, B = 0.28466892, C = 0.55991073;

            float3 RGB(float y, float2 uv, float3 k)
            {
                float2 br = y + (2.0 - 2.0 * k.br) * uv;
                return saturate(float3(br.y, (y - dot(k.br, br)) / k.g, br.x));
            }

            float3 ReadLight(uint2 p)
            {
                uint y = Luma.Load(int3(p, 0));
                uint2 uv = Chroma.Load(int3(p / 2, 0));
                uint format = Options & 255;
                if (format == 2)
                {
                    float3 h = RGB((float(y >> 6) - 64.0) / 876.0, (float2(uv >> 6) - 512.0) / 896.0, BT2020);
                    float3 scene = h <= 0.5 ? h * h / 3.0 : (exp((h - C) / A) + B) / 12.0;
                    return scene * pow(dot(scene, BT2020), 0.2);
                }
                float3 matrixY = format == 1 ? float3(0.2126, 0.7152, 0.0722) : float3(0.299, 0.587, 0.114);
                float3 s = RGB((float(y) - 16.0) / 219.0, (float2(uv) - 128.0) / 224.0, matrixY);
                float3 light;
                if (format == 3)
                    light = s <= 0.04045 ? s / 12.92 : pow((s + 0.055) / 1.055, 2.4);
                else
                    light = s < 0.081 ? s / 4.5 : pow((s + 0.099) / 1.099, 1.0 / 0.45);
                // BT.709 primaries to BT.2020 with SDR white at 203 nits.
                return 0.203 * (light.r * float3(0.627404, 0.069097, 0.016391)
                              + light.g * float3(0.329283, 0.919540, 0.088013)
                              + light.b * float3(0.043313, 0.011363, 0.895595));
            }

            uint2 Size()
            {
                uint w, h;
                Canvas.GetDimensions(w, h);
                return uint2(w, h) / 2;
            }

            float3 Background(uint2 p, uint2 size)
            {
                return asfloat(uint3(Canvas[p], Canvas[p + uint2(size.x, 0)], Canvas[p + uint2(0, size.y)]));
            }

            [numthreads(16, 16, 1)]
            void Blend(uint3 id : SV_DispatchThreadID)
            {
                uint2 size = Size(), p = id.xy;
                if (any(p >= size)) return;
                int2 q = int2(p) - Origin;
                bool inside = all(uint2(q) < DrawSize) && Opacity != 0;
                if (!inside && Flags == 0) return;
                float3 light = Flags != 0 ? 0 : Background(p, size);
                if (inside)
                {
                    float opacity = float(Coverage(q) * Opacity) / 65025.0;
                    light = lerp(light, ReadLight(uint2(q) * SourceSize / DrawSize), opacity);
                }
                Canvas[p] = asuint(light.r);
                Canvas[p + uint2(size.x, 0)] = asuint(light.g);
                Canvas[p + uint2(0, size.y)] = asuint(light.b);
            }

            float3 Encode(uint2 p, uint2 size)
            {
                float3 light = Background(p, size);
                float luma = dot(light, BT2020);
                float3 s = luma > 0 ? saturate(light / pow(luma, 1.0 / 6.0)) : 0;
                float3 rgb = s <= 1.0 / 12.0 ? sqrt(3.0 * s) : A * log(max(12.0 * s - B, 1e-6)) + C;
                OutputY[p] = uint(round(64.0 + 876.0 * dot(rgb, BT2020))) << 6;
                return rgb;
            }

            [numthreads(16, 16, 1)]
            void WriteLuma(uint3 id : SV_DispatchThreadID)
            {
                uint2 size = Size(), p = 2 * id.xy;
                if (any(p >= size)) return;
                float3 rgb = Encode(p, size) + Encode(p + uint2(1, 0), size)
                           + Encode(p + uint2(0, 1), size) + Encode(p + 1, size);
                rgb *= 0.25;
                float2 uv = (rgb.br - dot(rgb, BT2020)) / (2.0 - 2.0 * BT2020.br);
                uint2 codes = uint2(round(clamp(512.0 + 896.0 * uv, 64.0, 960.0)));
                Canvas[size + id.xy] = (codes.x << 6) | (codes.y << 22);
            }

            [numthreads(16, 16, 1)]
            void WriteChroma(uint3 id : SV_DispatchThreadID)
            {
                uint2 size = Size();
                if (any(id.xy >= size / 2)) return;
                uint packed = Canvas[size + id.xy];
                OutputUV[id.xy] = uint2(packed & 65535, packed >> 16);
            }
            """;

        private void WriteP010(DxgiVideoDevice owner, DxgiNv12Unpacker unpack, int width, int height, nint output)
        {
            writeLuma ??= DxgiNv12Unpacker.CreateShader(owner.device.Pointer, "WriteLuma", HlgShader);
            writeChroma ??= DxgiNv12Unpacker.CreateShader(owner.device.Pointer, "WriteChroma", HlgShader);
            using var y = unpack.CreatePlane(output, 0, 57); // R16_UINT
            using var uv = unpack.CreatePlane(output, 1, 36); // R16G16_UINT
            nint ctx = owner.context.Pointer, view = y.Pointer;
            var setOutputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(ctx, 68);
            var setShader = (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Slot(ctx, 69);
            var dispatch = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(ctx, 41);
            uint x = (uint)(width + 31) / 32, rows = (uint)(height + 31) / 32;
            // D3D11 treats both planes as one resource for write conflicts.
            setOutputs(ctx, 1, 1, &view, null);
            setShader(ctx, writeLuma.Pointer, 0, 0);
            dispatch(ctx, x, rows, 1);
            view = 0;
            setOutputs(ctx, 1, 1, &view, null);
            view = uv.Pointer;
            setOutputs(ctx, 2, 1, &view, null);
            setShader(ctx, writeChroma.Pointer, 0, 0);
            dispatch(ctx, x, rows, 1);
        }
    }
}
