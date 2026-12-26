using System.Reflection;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using SkiaSharp;

static class PixelConversionCheck
{
    static readonly Func<ReadOnlySpan<byte>, int, int, int, ScreenFrame> Premultiplied =
        typeof(ScreenFrame).GetMethod("FromPremultipliedBgra32", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ReadOnlySpan<byte>, int, int, int, ScreenFrame>>();

    public static void Run()
    {
        // Transparent red, partially opaque green, opaque blue and transparent white.
        var straight = ScreenFrame.FromBgra32(
            [0, 0, 255, 0, 0, 255, 0, 129, 255, 0, 0, 255, 255, 255, 255, 0], 2, 2, 8);
        if (straight.Pixels.Span is not [82, 144, 41, 235, 177, 85] ||
            straight.Alpha.Span is not [0, 129, 255, 0])
            throw new IOException("Straight BGRA luma or alpha-weighted chroma changed");

        // Exercise every channel/alpha combination, including noncanonical RGB at zero alpha.
        Check(256, 256, 1024, (x, y) => (byte)y);
        Check(1, 1, 4, (_, _) => 0);
        Check(3, 5, 15, (x, y) => (byte)(x + y * 32));
        Check(5, 2, 28, (_, _) => 255);
        Check(4, 3, 16, (_, _) => 255);
        // Start the alpha plane at every possible position in the 2x2 traversal, or never.
        for (int first = 0; first <= 24; first++)
            Check(6, 4, 27, (x, y) => (byte)(y * 6 + x == first ? 254 : 255));

        foreach (var (size, stride) in new[] { (16, 7), (19, 12), (16, int.MaxValue) })
        {
            try { Premultiplied(new byte[size], 2, 2, stride); throw new IOException("Invalid BGRA buffer accepted"); }
            catch (ArgumentException) { }
        }
        Console.WriteLine("PASS: premultiplied BGRA matches separate conversion, stride, padding, alpha and frame ownership");
        CheckFrameReuse();
        CheckAllocations();
    }

    static void Check(int width, int height, int stride, Func<int, int, byte> alpha)
    {
        // No trailing row padding is required.
        var source = new byte[(height - 1) * stride + width * 4];
        int w = width + (width & 1), h = height + (height & 1);
        var mask = new byte[w * h];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = y * stride + x * 4;
            source[i] = (byte)x;
            source[i + 1] = (byte)((x * 7 + y) & 255);
            source[i + 2] = (byte)(255 - x);
            source[i + 3] = mask[y * w + x] = alpha(x, y);
        }
        var saved = source.ToArray();
        var frame = Premultiplied(source, width, height, stride);
        if (!saved.AsSpan().SequenceEqual(source)) throw new IOException("Modified borrowed BGRA pixels");
        Array.Clear(source);
        var expected = SeparateConversion(saved, width, height, stride);
        if (frame.Width != w || frame.Height != h || frame.Format != VideoLayerFormat.Nv12SrgbBt601 ||
            !frame.Pixels.Span.SequenceEqual(expected.Pixels.Span) || !frame.Alpha.Span.SequenceEqual(expected.Alpha.Span) ||
            !frame.Alpha.Span.SequenceEqual(mask.All(a => a == 255) ? [] : mask))
            throw new IOException($"Unexpected NV12 or alpha for {width}x{height}, stride {stride}");
    }

    // Former Skottie/WebKit conversion, accounting for any padding between rows.
    static ScreenFrame SeparateConversion(byte[] pixels, int width, int height, int stride)
    {
        for (int y = 0; y < height; y++)
        for (int i = y * stride; i < y * stride + width * 4; i += 4)
        {
            int a = pixels[i + 3];
            if (a is 0 or 255) continue;
            for (int c = 0; c < 3; c++)
                pixels[i + c] = (byte)Math.Min(255, (pixels[i + c] * 255 + a / 2) / a);
        }
        return ScreenFrame.FromBgra32(pixels, width, height, stride);
    }

    static void CheckFrameReuse()
    {
        foreach (var convert in new Func<ReadOnlySpan<byte>, int, int, int, ScreenFrame>[] { ScreenFrame.FromBgra32, Premultiplied })
        {
            var cache = new BgraFrameCache(3, 3, 16, convert);
            var source = new byte[44];
            Array.Fill(source, (byte)128);
            var first = cache.GetFrame(source);
            var pixels = first.Pixels.ToArray();
            var alpha = first.Alpha.ToArray();
            source[12] = 0; // Padding between rows isn't part of the image.
            if (!ReferenceEquals(first, cache.GetFrame(source.ToArray())))
                throw new IOException("Frame reuse depended on row padding or buffer identity");
            source[^1] = 255;
            var second = cache.GetFrame(source);
            if (second.Alpha.Span[10] != 255 || !ReferenceEquals(second, cache.GetFrame(source)))
                throw new IOException("Missed alpha change or did not update the comparison buffer");
            source[2] = 0;
            var third = cache.GetFrame(source);
            if (third.Pixels.Span.SequenceEqual(second.Pixels.Span) ||
                !first.Pixels.Span.SequenceEqual(pixels) || !first.Alpha.Span.SequenceEqual(alpha))
                throw new IOException("Missed color change or overwrote a published frame");
        }
    }

    static void CheckAllocations()
    {
        const int width = 640, height = 360;
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(new SKColor(127, 29, 250, 128));
        long copied = Measure(() => SeparateConversion(bitmap.Bytes, width, height, bitmap.RowBytes));
        long direct = Measure(() => Premultiplied(bitmap.GetPixelSpan(), width, height, bitmap.RowBytes));
        var cache = new BgraFrameCache(width, height, bitmap.RowBytes, Premultiplied);
        long repeated = Measure(() => cache.GetFrame(bitmap.GetPixelSpan()));
        byte[] changing = bitmap.Bytes;
        long moving = Measure(() =>
        {
            changing[^1] ^= 1;
            return cache.GetFrame(changing);
        });
        if (repeated != 0 || moving > direct + 4096)
            throw new IOException($"Unexpected managed bytes/frame, repeated {repeated}, moving {moving}");
        bitmap.Erase(SKColors.Black);
        long opaque = Measure(() => Premultiplied(bitmap.GetPixelSpan(), width, height, bitmap.RowBytes));
        const int pixels = width * height;
        // Allow small runtime and object overhead beyond the owned planes.
        if (copied < pixels * 13 / 2 || direct > pixels * 5 / 2 + 4096 || opaque > pixels * 3 / 2 + 4096)
            throw new IOException($"Unexpected bytes/frame, copied {copied}, direct {direct}, opaque {opaque}");
        Console.WriteLine($"PASS: {width}x{height} managed bytes/frame, copied {copied}, direct {direct}, opaque {opaque}, repeated {repeated}, moving {moving}");

        static long Measure(Func<ScreenFrame> convert)
        {
            convert();
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++) convert();
            return (GC.GetAllocatedBytesForCurrentThread() - start) / 8;
        }
    }
}
