using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Devices;

// Coordinates are physical pixels. Map shared edges with the same rounding to
// avoid seams on a virtual desktop with negative origins or mixed display DPI.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CaptureRect(int Left, int Top, int Right, int Bottom)
{
    private int Width => Right - Left;
    private int Height => Bottom - Top;

    internal CaptureRect Fit((int Width, int Height) canvas)
    {
        double scale = Math.Min((double)canvas.Width / Width, (double)canvas.Height / Height);
        int w = Math.Clamp((int)Math.Round(Width * scale), 1, canvas.Width);
        int h = Math.Clamp((int)Math.Round(Height * scale), 1, canvas.Height);
        int x = (canvas.Width - w) / 2, y = (canvas.Height - h) / 2;
        return new(x, y, x + w, y + h);
    }

    internal CaptureRect Project(CaptureRect desktop, CaptureRect output)
    {
        int X(int x) => output.Left + (int)Math.Round((double)(x - desktop.Left) * output.Width / desktop.Width);
        int Y(int y) => output.Top + (int)Math.Round((double)(y - desktop.Top) * output.Height / desktop.Height);
        return new(X(Left), Y(Top), X(Right), Y(Bottom));
    }

    internal void Draw(ReadOnlySpan<byte> pixels, int pitch, (int Width, int Height) size, Span<byte> canvas, int stride)
    {
        if (Width <= 0 || Height <= 0) return;
        long stepX = ((long)size.Width << 16) / Width, stepY = ((long)size.Height << 16) / Height;
        for (int y = 0; y < Height; y++)
        {
            var row = canvas.Slice((Top + y) * stride + Left * 4, Width * 4);
            if (Width == size.Width && Height == size.Height)
            {
                pixels.Slice(y * pitch, row.Length).CopyTo(row);
                continue;
            }
            long fy = Math.Clamp(stepY * y + stepY / 2 - 32768, 0, (size.Height - 1L) << 16);
            int first = (int)(fy >> 16), second = Math.Min(first + 1, size.Height - 1);
            var a = MemoryMarshal.Cast<byte, uint>(pixels.Slice(first * pitch, size.Width * 4));
            var b = MemoryMarshal.Cast<byte, uint>(pixels.Slice(second * pitch, size.Width * 4));
            var output = MemoryMarshal.Cast<byte, uint>(row);
            for (int x = 0; x < output.Length; x++)
            {
                long fx = Math.Clamp(stepX * x + stepX / 2 - 32768, 0, (size.Width - 1L) << 16);
                int left = (int)(fx >> 16), right = Math.Min(left + 1, size.Width - 1);
                uint weight = (uint)(fx >> 8) & 255;
                output[x] = Blend(Blend(a[left], a[right], weight), Blend(b[left], b[right], weight), (uint)(fy >> 8) & 255);
            }
        }
    }

    // Interpolate two independent pairs of BGRA channels with 8-bit weights.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Blend(uint a, uint b, uint weight)
    {
        const uint mask = 0x00ff00ff;
        uint rb = (a & mask) * (256 - weight) + (b & mask) * weight;
        uint ga = ((a >> 8) & mask) * (256 - weight) + ((b >> 8) & mask) * weight;
        return ((rb >> 8) & mask) | (ga & ~mask);
    }
}
