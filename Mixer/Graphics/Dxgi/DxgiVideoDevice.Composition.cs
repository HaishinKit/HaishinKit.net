using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

public sealed partial class DxgiNv12Frame
{
    /// <summary>Checks layer geometry and device ownership. Shader and texture support are checked on first use.</summary>
    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
        => DxgiVideoDevice.CanBlend(width, height, layers, hlg: false);

    /// <summary>Composes borrowed NV12 textures in layer order without a CPU readback.
    /// Returns a new owned encoder texture. Inputs must remain live until the call returns.</summary>
    public static DxgiNv12Frame Compose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
    {
        if (!CanCompose(width, height, layers))
            throw new NotSupportedException("DXGI composition requires even NV12 layers with valid masks on one device and an even canvas.");
        return ((DxgiNv12Frame)layers[0].Frame).Owner.Composite(width, height, layers);
    }
}

public sealed unsafe partial class DxgiVideoDevice
{
    private DxgiBlend? blend, hlgBlend;

    internal static bool CanBlend(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, bool hlg)
    {
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0 ||
            layers.Length is < 1 or > 128 || layers[0].Frame is not DxgiVideoFrame first) return false;
        foreach (ref readonly var layer in layers)
            if (layer.Frame is not DxgiVideoFrame frame || !frame.IsOnDevice(first.Owner) ||
                frame.Width > 8192 || frame.Height > 8192 || layer.DrawWidth > 8192 ||
                layer.DrawHeight > 8192 || !layer.IsValid(hlg)) return false;
        return true;
    }

    private long retryColorAt;

    // Only for the playback adapter. The source was cropped by the decoder and
    // must not escape as BT.601 until conversion has completed.
    internal DxgiNv12Frame? TryNormalize(DxgiNv12Frame source, bool fullRange, bool bt709)
    {
        if (source.Width > 8192 || source.Height > 8192 || !source.IsOnDevice(this) ||
            Interlocked.Read(ref retryColorAt) > Environment.TickCount64) return null;
        try
        {
            var layer = new GpuVideoLayer(source, 0, 0, source.Width, source.Height);
            return Composite(source.Width, source.Height, new ReadOnlySpan<GpuVideoLayer>(in layer),
                (fullRange ? 1 : 0) | (bt709 ? 2 : 0));
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error) || error is NotImplementedException)
        {
            // Drivers without plane views still have a host conversion path.
            Interlocked.Exchange(ref retryColorAt, Environment.TickCount64 + 1000);
            return null;
        }
    }

    internal DxgiNv12Frame CreatePreview(DxgiP010Frame source)
    {
        var layer = new GpuVideoLayer(source, 0, 0, source.Width, source.Height);
        return Composite(source.Width, source.Height, new ReadOnlySpan<GpuVideoLayer>(in layer));
    }

    internal DxgiNv12Frame Composite(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, int color = 0)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            unpacker ??= new DxgiNv12Unpacker(device.Pointer);
            blend ??= new DxgiBlend(device.Pointer);
            blend.Draw(this, unpacker, width, height, layers, color);
            var output = CreateTexture(width, height, shared: false);
            try
            {
                unpacker.Record(device.Pointer, context.Pointer, blend.Packed, output.Pointer, width, height);
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context.Pointer, 111))(context.Pointer);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(device.Pointer, 39))(device.Pointer));
                return new DxgiNv12Frame(this, output, width, height);
            }
            catch { output.Dispose(); throw; }
        }
    }

    // R32_UINT typed UAV loads are supported by shader model 5.0. Each thread owns one
    // four-byte word in the same packed NV12 layout as the Vulkan compositor. A dispatch
    // per layer preserves blend order without requiring typed UAV loads on NV12 planes.
    private sealed partial class DxgiBlend : IDisposable
    {
        private const string Common = """
            Texture2D<uint> Luma : register(t0);
            Texture2D<uint2> Chroma : register(t1);
            Texture2D<uint> Alpha : register(t2);
            RWTexture2D<uint> Canvas : register(u0);
            cbuffer Layer : register(b0)
            {
                int2 Origin;
                uint2 DrawSize;
                uint2 SourceSize;
                uint Opacity;
                uint Flags; // Blend: first layer. ConvertColor: full range and BT.709 bits.
                int2 MaskSize;
                float Radius;
                uint Options; // VideoLayerFormat in the low byte, alpha plane in bit 8.
            };

            uint Coverage(int2 p)
            {
                uint a = 255;
                if ((Options & 256) != 0)
                    a = Alpha.Load(int3(uint2(p) * SourceSize / DrawSize, 0));
                if (Radius <= 0) return a;
                // ScreenPlacement centers the unexpanded viewport on an even pixel.
                p += ((MaskSize - int2(DrawSize)) / 2) & ~1;
                if (any(p < 0) || any(p >= MaskSize)) return 0;
                float2 d = Radius - (float2(min(p, MaskSize - 1 - p)) + 0.5);
                if (any(d <= 0)) return a;
                return uint(a * saturate(Radius + 0.5 - length(d)) + 0.5);
            }
            """;

        private const string Shader = Common + """
            uint EffectiveOpacity(int2 p, bool uv)
            {
                if (Radius <= 0 && (Options & 256) == 0) return Opacity;
                uint a = Coverage(p);
                if (uv)
                    a = (a + Coverage(p + int2(1, 0)) + Coverage(p + int2(0, 1)) + Coverage(p + 1) + 2) / 4;
                return (a * Opacity + 127) / 255;
            }

            // Convert two chroma pairs per packed word with the same integer
            // rounding and studio-range clamps as Nv12Color.ToLimitedBt601.
            [numthreads(16, 16, 1)]
            void ConvertColor(uint3 id : SV_DispatchThreadID)
            {
                uint width = SourceSize.x, height = SourceSize.y;
                if (id.x * 4 >= width || id.y >= height * 3 / 2) return;
                bool uv = id.y >= height;
                uint row = uv ? id.y - height : id.y / 2;
                uint result = 0;
                [unroll]
                for (uint i = 0; i < 2; i++)
                {
                    uint x = id.x * 4 + i * 2;
                    if (x >= width) continue;
                    int2 pair = int2(Chroma.Load(int3(x / 2, row, 0)));
                    int2 samples = pair;
                    if (!uv)
                        samples = int2(Luma.Load(int3(x, id.y, 0)), Luma.Load(int3(x + 1, id.y, 0)));
                    if ((Flags & 1) != 0)
                    {
                        pair = 16 + (pair * 224 + 127) / 255;
                        samples = uv ? pair : 16 + (samples * 219 + 127) / 255;
                    }
                    if ((Flags & 2) != 0)
                    {
                        int cb = pair.x - 128, cr = pair.y - 128;
                        if (uv)
                            samples = clamp(128 + ((int2(16218 * cb - 1813 * cr,
                                -1187 * cb + 16112 * cr) + 8192) >> 14), 16, 240);
                        else
                            samples = clamp(samples + ((1627 * cb + 3141 * cr + 8192) >> 14), 16, 235);
                    }
                    result |= (uint(samples.x) | (uint(samples.y) << 8)) << (16 * i);
                }
                Canvas[id.xy] = result;
            }

            [numthreads(16, 16, 1)]
            void Blend(uint3 id : SV_DispatchThreadID)
            {
                uint words, rows;
                Canvas.GetDimensions(words, rows);
                if (id.x >= words || id.y >= rows) return;
                uint height = rows * 2 / 3;
                bool uv = id.y >= height;
                uint y = uv ? (id.y - height) * 2 : id.y;
                // After the first pass only update words intersecting this layer.
                int left = int(id.x) * 4;
                if (Flags == 0 && (left + 3 < Origin.x || left >= Origin.x + int(DrawSize.x) ||
                    int(y) < Origin.y || int(y) >= Origin.y + int(DrawSize.y))) return;
                uint background = Flags != 0 ? (uv ? 0x80808080u : 0x10101010u) : Canvas[id.xy];
                uint result = 0;
                [unroll]
                for (uint i = 0; i < 4; i++)
                {
                    uint x = id.x * 4 + i;
                    uint dst = (background >> (8 * i)) & 255;
                    int2 p = int2(uv ? x & ~1u : x, y) - Origin;
                    if (all(uint2(p) < DrawSize))
                    {
                        uint2 s = uint2(p) * SourceSize / DrawSize;
                        uint src;
                        if (uv)
                        {
                            uint2 pair = Chroma.Load(int3(s / 2, 0));
                            src = (x & 1) == 0 ? pair.x : pair.y;
                        }
                        else src = Luma.Load(int3(s, 0));
                        uint opacity = EffectiveOpacity(p, uv);
                        dst = (dst * (255 - opacity) + src * opacity + 127) / 255;
                    }
                    result |= dst << (8 * i);
                }
                Canvas[id.xy] = result;
            }
            """;

        private readonly ComObject shader, constants;
        private readonly bool hlg;
        private readonly Source nv12 = new(), p010 = new(), alpha = new();
        private ComObject? canvas, target, convert;
        private int canvasWidth, canvasHeight;
        public nint Packed => canvas!.Pointer;

        public DxgiBlend(nint device, bool hlg = false)
        {
            this.hlg = hlg;
            shader = DxgiNv12Unpacker.CreateShader(device, "Blend", hlg ? HlgShader : Shader);
            try
            {
                // D3D11_BUFFER_DESC, 48-byte D3D11_BIND_CONSTANT_BUFFER.
                uint* description = stackalloc uint[6] { 48, 0, 4, 0, 0, 0 };
                nint buffer;
                CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, uint*, nint, nint*, int>)Slot(device, 3))(
                    device, description, 0, &buffer));
                constants = new ComObject(buffer);
            }
            catch { shader.Dispose(); throw; }
        }

        // Decoder and encoder textures do not necessarily have D3D11_BIND_SHADER_RESOURCE.
        // Grow one staging texture per input format. A mask is uploaded only when present.
        private sealed class Source : IDisposable
        {
            public ComObject? Texture, Y, UV;
            private int width, height;

            public void Ensure(DxgiVideoDevice owner, DxgiNv12Unpacker unpack, int w, int h, uint format)
            {
                if (width >= w && height >= h) return;
                w = Math.Max(width, w);
                h = Math.Max(height, h);
                var description = Description(w, h);
                description.Format = format;
                description.BindFlags = ShaderResourceBind;
                var next = owner.AllocateTexture(description);
                ComObject? y = null;
                try
                {
                    // P010 uses R16_UINT and R16G16_UINT, NV12 uses R8_UINT and R8G8_UINT.
                    y = unpack.CreateInputPlane(next.Pointer, 0, format == TextureP010 ? 57u : 62u);
                    var uv = format == 62 ? null : unpack.CreateInputPlane(next.Pointer, 1, format == TextureP010 ? 36u : 50u);
                    Dispose();
                    (Texture, Y, UV) = (next, y, uv);
                    (width, height) = (w, h);
                }
                catch { y?.Dispose(); next.Dispose(); throw; }
            }

            public void Dispose()
            {
                Y?.Dispose();
                UV?.Dispose();
                Texture?.Dispose();
            }
        }

        private void Prepare(DxgiVideoDevice owner, int width, int height)
        {
            if (width == canvasWidth && height == canvasHeight) return;
            // NV12 rows are independently padded to four bytes. Unpack only reads
            // the destination width. HLG uses four quadrants for R, G, B and UV.
            var packed = hlg ? Description(width * 2, height * 2) : Description((width + 3) / 4, height * 3 / 2);
            packed.Format = TextureR32UInt;
            packed.BindFlags = ShaderResourceBind | UnorderedAccessBind;
            var texture = owner.AllocateTexture(packed);
            try
            {
                nint device = owner.device.Pointer, view;
                CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Slot(device, 8))(
                    device, texture.Pointer, 0, &view));
                target?.Dispose();
                canvas?.Dispose();
                target = new ComObject(view);
                canvas = texture;
                (canvasWidth, canvasHeight) = (width, height);
            }
            catch { texture.Dispose(); throw; }
        }

        public void Draw(DxgiVideoDevice owner, DxgiNv12Unpacker unpack, int width, int height,
            ReadOnlySpan<GpuVideoLayer> layers, int color, nint p010Output = 0)
        {
            bool preview = !hlg && layers[0].Frame is DxgiP010Frame;
            if (preview) PreparePreview(owner);
            if (color != 0)
                convert ??= DxgiNv12Unpacker.CreateShader(owner.device.Pointer, "ConvertColor", Shader);
            Prepare(owner, width, height);
            nint ctx = owner.context.Pointer;
            var setInputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(ctx, 67);
            var setOutputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(ctx, 68);
            var setShader = (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Slot(ctx, 69);
            var setConstants = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(ctx, 71);
            var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)Slot(ctx, 46);
            var update = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void*, uint, uint, void>)Slot(ctx, 48);
            var dispatch = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(ctx, 41);
            nint output = target!.Pointer, buffer = constants.Pointer;
            nint* inputs = stackalloc nint[3];
            nint* empty = stackalloc nint[3] { 0, 0, 0 };
            int* data = stackalloc int[12];
            uint* box = stackalloc uint[6] { 0, 0, 0, 0, 0, 1 };
            try
            {
                if (preview)
                {
                    nint table = curves!.Pointer;
                    setConstants(ctx, 1, 1, &table);
                }
                setShader(ctx, preview ? toneMap!.Pointer : color == 0 ? shader.Pointer : convert!.Pointer, 0, 0);
                setOutputs(ctx, 0, 1, &output, null);
                setConstants(ctx, 0, 1, &buffer);
                nint previous = 0;
                bool first = true;
                foreach (ref readonly var layer in layers)
                {
                    bool visible = layer.Opacity != 0 && layer.X < width && layer.Y < height &&
                        layer.X > -layer.DrawWidth && layer.Y > -layer.DrawHeight;
                    if (!first && !visible) continue;
                    var source = (DxgiVideoFrame)layer.Frame;
                    var input = source is DxgiP010Frame ? p010 : nv12;
                    input.Ensure(owner, unpack, source.Width, source.Height, source.TextureFormat);
                    inputs[0] = input.Y!.Pointer;
                    inputs[1] = input.UV!.Pointer;
                    inputs[2] = 0;
                    if (!layer.Alpha.IsEmpty)
                    {
                        alpha.Ensure(owner, unpack, source.Width, source.Height, 62); // R8_UINT
                        box[3] = (uint)source.Width;
                        box[4] = (uint)source.Height;
                        fixed (byte* pixels = layer.Alpha.Span)
                            update(ctx, alpha.Texture!.Pointer, 0, box, pixels, (uint)source.Width, 0);
                        inputs[2] = alpha.Y!.Pointer;
                    }
                    if (source.Pointer != previous)
                    {
                        copy(ctx, input.Texture!.Pointer, 0, 0, 0, 0, source.Pointer, 0, 0);
                        previous = source.Pointer;
                    }
                    data[0] = visible ? layer.X : 0;
                    data[1] = visible ? layer.Y : 0;
                    data[2] = layer.DrawWidth;
                    data[3] = layer.DrawHeight;
                    data[4] = source.Width;
                    data[5] = source.Height;
                    data[6] = visible ? layer.Opacity : 0;
                    data[7] = color != 0 ? color : first ? 1 : 0;
                    data[8] = layer.MaskWidth;
                    data[9] = layer.MaskHeight;
                    data[10] = BitConverter.SingleToInt32Bits(layer.EffectiveRadius);
                    data[11] = (int)layer.Format | (layer.Alpha.IsEmpty ? 0 : 256);
                    update(ctx, buffer, 0, null, data, 0, 0);
                    setInputs(ctx, 0, 3, inputs);
                    if (hlg) dispatch(ctx, (uint)(width + 15) / 16, (uint)(height + 15) / 16, 1);
                    else if (preview) dispatch(ctx, (uint)(width + 63) / 64, (uint)(height + 31) / 32, 1);
                    else dispatch(ctx, (uint)(width + 63) / 64, (uint)(height * 3 / 2 + 15) / 16, 1);
                    setInputs(ctx, 0, 3, empty);
                    first = false;
                }
                if (hlg) WriteP010(owner, unpack, width, height, p010Output);
            }
            finally
            {
                setInputs(ctx, 0, 3, empty);
                setOutputs(ctx, 0, hlg ? 3u : 1u, empty, null);
                setConstants(ctx, 0, preview ? 2u : 1u, empty);
                setShader(ctx, 0, 0, 0);
            }
        }

        public void Dispose()
        {
            target?.Dispose();
            canvas?.Dispose();
            nv12.Dispose();
            p010.Dispose();
            alpha.Dispose();
            writeLuma?.Dispose();
            writeChroma?.Dispose();
            curves?.Dispose();
            toneMap?.Dispose();
            convert?.Dispose();
            constants.Dispose();
            shader.Dispose();
        }
    }
}
