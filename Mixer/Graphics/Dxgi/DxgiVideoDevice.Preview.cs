using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Video;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class DxgiVideoDevice
{
    private sealed partial class DxgiBlend
    {
        private ComObject? toneMap, curves;

        private void PreparePreview(DxgiVideoDevice owner)
        {
            if (curves != null) return;
            nint device = owner.device.Pointer;
            toneMap ??= DxgiNv12Unpacker.CreateShader(device, "ToneMap", PreviewShader);
            const int bytes = HlgSdrConverter.CurveBufferBytes;
            uint* description = stackalloc uint[6] { bytes, 0, 4, 0, 0, 0 };
            nint buffer;
            CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, uint*, nint, nint*, int>)Slot(device, 3))(
                device, description, 0, &buffer));
            curves = new ComObject(buffer);
            var data = new byte[bytes];
            HlgSdrConverter.CopyCurves(data);
            nint ctx = owner.context.Pointer;
            fixed (byte* lut = data)
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void*, uint, uint, void>)Slot(ctx, 48))(
                    ctx, buffer, 0, null, lut, 0, 0);
        }

        private const string PreviewShader = Common + """
            cbuffer Curves : register(b1) { float4 Lut[3072]; };
            static const float3 Bt601 = float3(0.299, 0.587, 0.114);

            float Lookup(uint offset, float value)
            {
                uint i = offset + uint(saturate(value) * 4095.0 + 0.5);
                return Lut[i >> 2][i & 3];
            }

            float3 ToSdr(uint2 p, float2 uv)
            {
                float y = (float(Luma.Load(int3(p, 0)) >> 6) - 64.0) / 876.0;
                float r = y + 1.4746 * uv.y, b = y + 1.8814 * uv.x;
                float g = (y - 0.2627 * r - 0.0593 * b) / 0.6780;
                float3 light = float3(Lookup(0, r), Lookup(0, g), Lookup(0, b));
                light *= Lookup(4096, dot(light, float3(0.2627, 0.6780, 0.0593)));
                return float3(Lookup(8192, dot(light, float3(1.6605, -0.5876, -0.0728))),
                              Lookup(8192, dot(light, float3(-0.1246, 1.1329, -0.0083))),
                              Lookup(8192, dot(light, float3(-0.0182, -0.1006, 1.1187))));
            }

            uint Code(float3 rgb) { return uint(16.5 + 219.0 * dot(rgb, Bt601)); }

            [numthreads(16, 16, 1)]
            void ToneMap(uint3 id : SV_DispatchThreadID)
            {
                if (id.x * 4 >= SourceSize.x || id.y * 2 >= SourceSize.y) return;
                uint3 packed = 0;
                [unroll]
                for (uint i = 0; i < 2; ++i)
                {
                    uint2 p = uint2(4 * id.x + 2 * i, 2 * id.y);
                    if (p.x >= SourceSize.x) continue;
                    float2 uv = (float2(Chroma.Load(int3(p / 2, 0)) >> 6) - 512.0) / 896.0;
                    float3 a = ToSdr(p, uv), b = ToSdr(p + uint2(1, 0), uv);
                    float3 c = ToSdr(p + uint2(0, 1), uv), d = ToSdr(p + 1, uv);
                    float3 mean = (a + b + c + d) * 0.25;
                    float2 diff = mean.br - dot(mean, Bt601);
                    uint2 pair = uint2(clamp(128.5 + 224.0 * diff / float2(1.772, 1.402), 16.0, 240.0));
                    packed |= uint3(Code(a) | (Code(b) << 8), Code(c) | (Code(d) << 8),
                                    pair.x | (pair.y << 8)) << (16 * i);
                }
                Canvas[uint2(id.x, 2 * id.y)] = packed.x;
                Canvas[uint2(id.x, 2 * id.y + 1)] = packed.y;
                Canvas[uint2(id.x, SourceSize.y + id.y)] = packed.z;
            }
            """;
    }
}
