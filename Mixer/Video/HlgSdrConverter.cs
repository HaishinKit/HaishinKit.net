using System.Numerics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Mixer.Video;

/// <summary>Converts tightly packed limited-range P010 BT.2020 HLG to limited-range BT.601 NV12 SDR.</summary>
/// <remarks>Uses a nominal 1000 cd/m2 HLG display and 203 cd/m2 SDR reference white.
/// This software preview mapping preserves the source and copies an optional straight-alpha plane.</remarks>
public static class HlgSdrConverter
{
    private const int CurveSteps = 4095;
    private static readonly Vector3 Bt2020 = new(0.2627f, 0.6780f, 0.0593f);
    private static readonly Vector3 Bt601 = new(0.299f, 0.587f, 0.114f);
    private static readonly float[] SceneLight = CreateCurve(signal => signal <= 0.5f
        ? signal * signal / 3
        : (MathF.Exp((signal - 0.55991073f) / 0.17883277f) + 0.28466892f) / 12);
    private static readonly float[] DisplayScale = CreateCurve(sceneLuminance =>
    {
        float displayLuminance = MathF.Pow(sceneLuminance, 1.2f);
        // Relative to 203 cd/m² SDR reference white on a nominal 1000 cd/m² HLG display.
        const float sdrWhite = 0.203f;
        float relative = displayLuminance / sdrWhite;
        float mapped = relative * (1 + relative * sdrWhite * sdrWhite) / (1 + relative);
        return sceneLuminance > 0 ? mapped / sceneLuminance : 0;
    });
    private static readonly float[] SdrSignal = CreateCurve(linear => linear < 0.018f
        ? 4.5f * linear
        : 1.099f * MathF.Pow(linear, 0.45f) - 0.099f);

    // The preview shader uses the same 4096-entry LUTs and nearest-sample mapping.
    internal const int CurveBufferBytes = 3 * (CurveSteps + 1) * sizeof(float);
    internal static void CopyCurves(Span<byte> buffer)
    {
        var curves = MemoryMarshal.Cast<byte, float>(buffer);
        SceneLight.CopyTo(curves);
        DisplayScale.CopyTo(curves[SceneLight.Length..]);
        SdrSignal.CopyTo(curves[(SceneLight.Length + DisplayScale.Length)..]);
    }

    public static ScreenFrame Convert(ScreenFrame frame, CancellationToken cancellation = default)
    {
        Validate(frame);
        cancellation.ThrowIfCancellationRequested();
        var target = new byte[frame.Pixels.Length / 2];
        ConvertValidatedPixels(frame, target, cancellation);
        return new ScreenFrame(target, frame.Width, frame.Height, frame.Alpha.IsEmpty ? default : frame.Alpha.ToArray());
    }

    // Both entry points validate the P010 frame before providing an exact-size NV12 target.
    internal static void ConvertValidatedPixels(ScreenFrame frame, byte[] target, CancellationToken cancellation)
    {
        int width = frame.Width;
        int height = frame.Height;
        int luma = width * height;
        int bands = luma < 640 * 360 ? 1 : Math.Min(4, Environment.ProcessorCount);
        if (bands == 1)
        {
            ConvertRows(frame.Pixels, target, width, luma, 0, height, cancellation);
        }
        else
        {
            // P010 and NV12 share one chroma row per two luma rows. Whole row pairs
            // keep writes to each luma/chroma band disjoint.
            int rowPairs = height / 2;
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands, CancellationToken = cancellation },
                band => ConvertRows(frame.Pixels, target, width, luma,
                    rowPairs * band / bands * 2, rowPairs * (band + 1) / bands * 2, cancellation));
        }
    }

    internal static void Validate(ScreenFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Format != VideoLayerFormat.P010HlgBt2020)
            throw new ArgumentException("Expected tightly packed limited-range P010 BT.2020 HLG.", nameof(frame));
        int bytes = Nv12Size.ByteCount(frame.Width, frame.Height);
        if (frame.Pixels.Length != checked(bytes * 2) ||
            (!frame.Alpha.IsEmpty && frame.Alpha.Length != checked(frame.Width * frame.Height)))
            throw new ArgumentException("Invalid P010 pixels or alpha plane length.", nameof(frame));
    }

    private static void ConvertRows(ReadOnlyMemory<byte> pixels, byte[] target, int width, int luma,
        int firstRow, int endRow, CancellationToken cancellation)
    {
        using var borrowed = GpuPlaybackDecoderFactory.BorrowPixels(pixels);
        var source = MemoryMarshal.Cast<byte, ushort>(borrowed.Span);
        for (int y = firstRow; y < endRow; y += 2)
        {
            cancellation.ThrowIfCancellationRequested();
            int top = y * width;
            int bottom = top + width;
            int chroma = luma + top / 2;
            for (int x = 0; x < width; x += 2)
            {
                int uv = chroma + x;
                float cb = ((source[uv] >> 6) - 512) / 896f;
                float cr = ((source[uv + 1] >> 6) - 512) / 896f;
                var r0 = ToSdr(source[top + x], cb, cr);
                var r1 = ToSdr(source[top + x + 1], cb, cr);
                var r2 = ToSdr(source[bottom + x], cb, cr);
                var r3 = ToSdr(source[bottom + x + 1], cb, cr);
                target[top + x] = ToLuma(r0);
                target[top + x + 1] = ToLuma(r1);
                target[bottom + x] = ToLuma(r2);
                target[bottom + x + 1] = ToLuma(r3);
                Vector3 mean = (r0 + r1 + r2 + r3) / 4;
                float meanLuma = Vector3.Dot(mean, Bt601);
                target[uv] = Quantize(128 + 224 * (mean.Z - meanLuma) / 1.772f, 16, 240);
                target[uv + 1] = Quantize(128 + 224 * (mean.X - meanLuma) / 1.402f, 16, 240);
            }
        }
    }

    private static Vector3 ToSdr(ushort y10, float cb, float cr)
    {
        float y = ((y10 >> 6) - 64) / 876f;
        float r = y + 1.4746f * cr;
        float b = y + 1.8814f * cb;
        float g = (y - Bt2020.X * r - Bt2020.Z * b) / Bt2020.Y;
        var linear = new Vector3(Lookup(SceneLight, r), Lookup(SceneLight, g), Lookup(SceneLight, b));
        linear *= Lookup(DisplayScale, Vector3.Dot(linear, Bt2020));

        // BT.2020 primaries to BT.709 primary coordinates before SDR encoding.
        var sdr = new Vector3(
            1.6605f * linear.X - 0.5876f * linear.Y - 0.0728f * linear.Z,
            -0.1246f * linear.X + 1.1329f * linear.Y - 0.0083f * linear.Z,
            -0.0182f * linear.X - 0.1006f * linear.Y + 1.1187f * linear.Z);
        return new(Lookup(SdrSignal, sdr.X), Lookup(SdrSignal, sdr.Y), Lookup(SdrSignal, sdr.Z));
    }

    private static byte ToLuma(Vector3 rgb) => Quantize(16 + 219 * Vector3.Dot(rgb, Bt601), 16, 235);
    private static byte Quantize(float value, int min, int max) => (byte)Math.Clamp((int)(value + 0.5f), min, max);
    private static float Lookup(float[] curve, float value) =>
        curve[(int)(Math.Clamp(value, 0, 1) * CurveSteps + 0.5f)];

    private static float[] CreateCurve(Func<float, float> create)
    {
        var values = new float[CurveSteps + 1];
        for (int i = 0; i <= CurveSteps; i++)
            values[i] = create((float)i / CurveSteps);
        return values;
    }
}
