using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using LayerSource = HaishinKit.Mixer.Graphics.GpuPlaybackDecoderFactory.LayerSource;

namespace HaishinKit.Mixer.Video;

/// <summary>Composes SDR and limited-range BT.2020 HLG layers into a tightly packed P010 frame without Vulkan.</summary>
public static class P010HlgCompositor
{
    // Same display-light blending as hlg-compose.comp (203 nit SDR white on a 1000 nit display).
    static readonly Vector3 Bt2020 = new(.2627f, .6780f, .0593f);
    static readonly Vector3 Bt601 = new(.299f, .587f, .114f);
    static readonly Vector3 Bt709 = new(.2126f, .7152f, .0722f);
    const float A = .17883277f, B = .28466892f, C = .55991073f;
    const int Steps = 8192;
    static readonly float[] InverseHlg = Curve(x => x <= .5f ? x * x / 3 : (MathF.Exp((x - C) / A) + B) / 12);
    static readonly float[] InverseSdr = Curve(x => x < .081f ? x / 4.5f : MathF.Pow((x + .099f) / 1.099f, 1 / .45f));
    static readonly float[] InverseSrgb = Curve(x => x <= .04045f ? x / 12.92f : MathF.Pow((x + .055f) / 1.055f, 2.4f));
    static readonly float[] ForwardLog = Curve(x => A * MathF.Log(Math.Max(12 * x - B, 1e-6f)) + C);

    /// <summary>Layers are ordered back to front and must remain unchanged until this call returns.</summary>
    public static void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Length != checked(Nv12Size.ByteCount(width, height) * 2))
            throw new ArgumentException("Expected one packed P010 frame.", nameof(destination));
        int background = Nv12Compositor.ValidateAndFindBackground(width, height, layers, destination, hlg: true);

        // A full-size opaque HLG source requires neither a color conversion nor resampling.
        if (background >= 0 && background == layers.Length - 1 && layers[background].Format == VideoLayerFormat.P010HlgBt2020)
        {
            GpuPlaybackDecoderFactory.CopyPixels(layers[background], destination);
            return;
        }
        if (background > 0) layers = layers[background..];
        int count = layers.Length;
        var scene = ArrayPool<LayerSource>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++) scene[i] = new(layers[i]);
            int bands = width * height < 320 * 180 ? 1 : Math.Min(6, Environment.ProcessorCount);
            if (bands == 1)
            {
                Rows(width, height, scene.AsSpan(0, count), destination, 0, height);
                return;
            }
            ParallelRows(width, height, scene, count, destination, bands);
        }
        finally
        {
            // Keep the owners reachable until every worker has stopped reading.
            ArrayPool<LayerSource>.Shared.Return(scene, clearArray: true);
        }
    }

    // Keep the closure off the passthrough path. Each worker owns whole row pairs and their chroma row.
    static void ParallelRows(int width, int height, LayerSource[] scene, int count, byte[] destination, int bands) =>
        Parallel.For(0, bands, i => Rows(width, height, scene.AsSpan(0, count), destination,
            height / 2 * i / bands * 2, height / 2 * (i + 1) / bands * 2));

    static void Rows(int width, int height, ReadOnlySpan<LayerSource> layers, byte[] destination, int start, int end)
    {
        var dst = MemoryMarshal.Cast<byte, ushort>(destination.AsSpan());
        for (int y = start; y < end; y += 2)
        for (int x = 0; x < width; x += 2)
        {
            var a = Signal(x, y, layers);
            var b = Signal(x + 1, y, layers);
            var c = Signal(x, y + 1, layers);
            var d = Signal(x + 1, y + 1, layers);
            int i = y * width + x;
            dst[i] = Luma(a);
            dst[i + 1] = Luma(b);
            dst[i + width] = Luma(c);
            dst[i + width + 1] = Luma(d);
            var mean = (a + b + c + d) * .25f;
            float luma = Vector3.Dot(mean, Bt2020);
            int uv = (height + y / 2) * width + x;
            dst[uv] = Pack(512 + 896 * (mean.Z - luma) / 1.8814f, 960);
            dst[uv + 1] = Pack(512 + 896 * (mean.X - luma) / 1.4746f, 960);
        }
    }

    static Vector3 Signal(int x, int y, ReadOnlySpan<LayerSource> layers)
    {
        Vector3 light = default;
        foreach (ref readonly var source in layers)
        {
            ref readonly var layer = ref source.Layer;
            int dx = x - layer.X, dy = y - layer.Y;
            if ((uint)dx >= layer.DrawWidth || (uint)dy >= layer.DrawHeight || layer.Opacity == 0) continue;
            int sx = (int)((long)dx * layer.Width / layer.DrawWidth);
            int sy = (int)((long)dy * layer.Height / layer.DrawHeight);
            int pixel = sy * layer.Width + sx;
            int alpha = layer.Alpha.IsEmpty ? 255 : layer.Alpha.Span[pixel];
            if (layer.EffectiveRadius > 0)
            {
                int w = layer.MaskWidth, h = layer.MaskHeight;
                int u = dx + ((w - layer.DrawWidth) / 2 & ~1), v = dy + ((h - layer.DrawHeight) / 2 & ~1);
                if ((uint)u >= w || (uint)v >= h) continue;
                alpha = Nv12Compositor.RoundedAlpha(alpha, u, v, w, h, layer.EffectiveRadius);
            }
            if (alpha == 0) continue;
            int chroma = (layer.Height + sy / 2) * layer.Width + (sx & ~1);
            var color = Read(source.Span, layer.Format, pixel, chroma);
            light = Vector3.Lerp(light, color, alpha * layer.Opacity / 65025f);
        }
        float luma = Vector3.Dot(light, Bt2020);
        if (luma <= 0) return default;
        var scene = light / MathF.Pow(luma, 1f / 6);
        return new(Forward(scene.X), Forward(scene.Y), Forward(scene.Z));
    }

    static Vector3 Read(ReadOnlySpan<byte> pixels, VideoLayerFormat format, int pixel, int chroma)
    {
        if (format == VideoLayerFormat.P010HlgBt2020)
        {
            var words = MemoryMarshal.Cast<byte, ushort>(pixels);
            var rgb = Decode(((words[pixel] >> 6) - 64) / 876f, ((words[chroma] >> 6) - 512) / 896f,
                ((words[chroma + 1] >> 6) - 512) / 896f, Bt2020, InverseHlg);
            return rgb * MathF.Pow(Vector3.Dot(rgb, Bt2020), .2f);
        }
        var sdr = Decode((pixels[pixel] - 16) / 219f, (pixels[chroma] - 128) / 224f, (pixels[chroma + 1] - 128) / 224f,
            format == VideoLayerFormat.Nv12Bt709 ? Bt709 : Bt601,
            format == VideoLayerFormat.Nv12SrgbBt601 ? InverseSrgb : InverseSdr);
        return .203f * new Vector3(
            .627404f * sdr.X + .329283f * sdr.Y + .043313f * sdr.Z,
            .069097f * sdr.X + .919540f * sdr.Y + .011363f * sdr.Z,
            .016391f * sdr.X + .088013f * sdr.Y + .895595f * sdr.Z);
    }

    static Vector3 Decode(float y, float u, float v, Vector3 weights, float[] curve)
    {
        float r = y + 2 * (1 - weights.X) * v;
        float b = y + 2 * (1 - weights.Z) * u;
        float g = (y - weights.X * r - weights.Z * b) / weights.Y;
        return new(Lookup(curve, r), Lookup(curve, g), Lookup(curve, b));
    }

    static float[] Curve(Func<float, float> f) => Enumerable.Range(0, Steps + 1).Select(i => f((float)i / Steps)).ToArray();
    static float Lookup(float[] curve, float x) => curve[(int)(Math.Clamp(x, 0, 1) * Steps + .5f)];
    static float Forward(float x) => x <= 1f / 12 ? MathF.Sqrt(3 * x) : Lookup(ForwardLog, x);
    static ushort Luma(Vector3 rgb) => Pack(64 + 876 * Vector3.Dot(rgb, Bt2020), 940);
    static ushort Pack(float code, int max) => (ushort)(Math.Clamp((int)(code + .5f), 64, max) << 6);
}
