using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Screens;

/// <summary>Tightly packed video and an optional per-pixel alpha plane.</summary>
public sealed record ScreenFrame(ReadOnlyMemory<byte> Pixels, int Width, int Height, ReadOnlyMemory<byte> Alpha = default)
{
    public VideoLayerFormat Format { get; init; }

    /// <summary>Converts straight BGRA32 to limited-range BT.601 NV12 with optional alpha.</summary>
    public static ScreenFrame FromBgra32(ReadOnlySpan<byte> bgra, int width, int height, int stride) =>
        ConvertBgra32(bgra, width, height, stride, premultiplied: false);

    /// <summary>Reads premultiplied BGRA32 synchronously. The returned planes never alias the source.</summary>
    internal static ScreenFrame FromPremultipliedBgra32(ReadOnlySpan<byte> bgra, int width, int height, int stride) =>
        ConvertBgra32(bgra, width, height, stride, premultiplied: true);

    private static ScreenFrame ConvertBgra32(ReadOnlySpan<byte> bgra, int width, int height, int stride, bool premultiplied)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (stride < (long)width * 4 || (long)(height - 1) * stride + (long)width * 4 > bgra.Length)
            throw new ArgumentException("The BGRA buffer or stride is too small.", nameof(bgra));

        int paddedWidth = checked(width + (width & 1));
        int paddedHeight = checked(height + (height & 1));
        byte[] pixels = new byte[Nv12Size.ByteCount(paddedWidth, paddedHeight)];
        int lumaSize = paddedWidth * paddedHeight;
        // Padding is transparent. Unpadded opaque frames need no alpha allocation.
        byte[]? alpha = paddedWidth != width || paddedHeight != height ? new byte[lumaSize] : null;
        for (int row = 0; row < paddedHeight; row += 2)
        {
            for (int column = 0; column < paddedWidth; column += 2)
            {
                int red = 0, green = 0, blue = 0, weight = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int y = row + dy, x = column + dx;
                        int address = y * paddedWidth + x;
                        if (x >= width || y >= height)
                        {
                            pixels[address] = 16;
                            continue;
                        }
                        int offset = y * stride + x * 4;
                        int b = bgra[offset], g = bgra[offset + 1], r = bgra[offset + 2], a = bgra[offset + 3];
                        if (premultiplied && a is > 0 and < 255)
                        {
                            b = Unpremultiply(b, a);
                            g = Unpremultiply(g, a);
                            r = Unpremultiply(r, a);
                        }
                        pixels[address] = Luma(r, g, b);
                        if (alpha == null && a != 255)
                        {
                            alpha = new byte[lumaSize];
                            // Earlier 2x2 blocks include pixels on both rows of this pair.
                            alpha.AsSpan(0, (row + 2) * paddedWidth).Fill(255);
                        }
                        if (alpha != null) alpha[address] = (byte)a;
                        red += r * a;
                        green += g * a;
                        blue += b * a;
                        weight += a;
                    }
                }
                int uv = lumaSize + row / 2 * paddedWidth + column;
                pixels[uv] = 128;
                pixels[uv + 1] = 128;
                if (weight == 0)
                    continue;

                int meanR = red / weight, meanG = green / weight, meanB = blue / weight;
                pixels[uv] = (byte)(((-38 * meanR - 74 * meanG + 112 * meanB + 128) >> 8) + 128);
                pixels[uv + 1] = (byte)(((112 * meanR - 94 * meanG - 18 * meanB + 128) >> 8) + 128);
            }
        }
        return new ScreenFrame(pixels, paddedWidth, paddedHeight, alpha)
        {
            Format = VideoLayerFormat.Nv12SrgbBt601
        };
    }

    /// <summary>Copies opaque BGRA32 to a packed limited-range BT.601 NV12 buffer, ignoring the fourth byte.</summary>
    public static void CopyOpaqueBgra32ToNv12(ReadOnlySpan<byte> bgra, int width, int height, int stride, Span<byte> destination)
    {
        int size = Nv12Size.ByteCount(width, height);
        if (stride < (long)width * 4 || (long)(height - 1) * stride + (long)width * 4 > bgra.Length)
            throw new ArgumentException("The BGRA buffer or stride is too small.", nameof(bgra));
        if (destination.Length < size || bgra.Overlaps(destination))
            throw new ArgumentException("The NV12 buffer must be large enough and separate from the source.", nameof(destination));

        CopyOpaqueBgra32ToNv12Core(bgra, width, height, stride, destination);
    }

    // Callers validate both buffers and the absolute stride. Bottom-up RGB32 starts
    // at the last stored row and advances toward offset zero with a negative stride.
    internal static void CopyOpaqueBgra32ToNv12Core(ReadOnlySpan<byte> bgra, int width, int height, int stride, Span<byte> destination)
    {
        int firstRow = stride < 0 ? (height - 1) * -stride : 0;
        int chroma = width * height;
        for (int y = 0; y < height; y += 2)
        {
            for (int x = 0; x < width; x += 2)
            {
                int r = 0, g = 0, b = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    int row = firstRow + (y + dy) * stride;
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int source = row + (x + dx) * 4;
                        int pixelB = bgra[source], pixelG = bgra[source + 1], pixelR = bgra[source + 2];
                        destination[(y + dy) * width + x + dx] = Luma(pixelR, pixelG, pixelB);
                        r += pixelR;
                        g += pixelG;
                        b += pixelB;
                    }
                }
                int uv = chroma + y / 2 * width + x;
                destination[uv] = (byte)(((-38 * (r / 4) - 74 * (g / 4) + 112 * (b / 4) + 128) >> 8) + 128);
                destination[uv + 1] = (byte)(((112 * (r / 4) - 94 * (g / 4) - 18 * (b / 4) + 128) >> 8) + 128);
            }
        }
    }

    private static int Unpremultiply(int channel, int alpha) => Math.Min(255, (channel * 255 + alpha / 2) / alpha);

    private static byte Luma(int r, int g, int b) => (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
}
