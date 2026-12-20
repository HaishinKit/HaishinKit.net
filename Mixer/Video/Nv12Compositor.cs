namespace HaishinKit.Mixer.Video;

/// <summary>A tightly packed video image and its destination rectangle on a canvas.</summary>
/// <remarks>Dimensions and destination coordinates must be even to align the chroma planes.</remarks>
public readonly record struct VideoLayer(
    ReadOnlyMemory<byte> Pixels,
    int Width,
    int Height,
    int X,
    int Y,
    int DrawWidth,
    int DrawHeight,
    byte Opacity = 255,
    ReadOnlyMemory<byte> Alpha = default)
{
    public VideoLayerFormat Format { get; init; }
    /// <summary>Corner radius in composition pixels, limited at draw time to half the shorter side.</summary>
    public double CornerRadius { get; init => field = double.IsFinite(value) && value > 0 ? value : 0; }
    internal (int Width, int Height) ClipSize { get; init; }
    /// <summary>Width of the centered corner mask in composition pixels, before aspect-fill expansion.</summary>
    public int MaskWidth => ClipSize.Width > 0 ? ClipSize.Width : DrawWidth;
    /// <summary>Height of the centered corner mask in composition pixels, before aspect-fill expansion.</summary>
    public int MaskHeight => ClipSize.Height > 0 ? ClipSize.Height : DrawHeight;
    internal float EffectiveRadius => (float)Math.Min(CornerRadius, Math.Min(MaskWidth, MaskHeight) / 2d);
}

public enum VideoLayerFormat
{
    Nv12Bt601,
    Nv12Bt709,
    P010HlgBt2020,
    Nv12SrgbBt601
}

public interface IVideoCompositor
{
    /// <summary>Composes limited-range NV12 layers into a tightly packed NV12 canvas.</summary>
    void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination);
}

/// <summary>A CPU compositor for scaling, positioning and blending NV12 layers.</summary>
public sealed class Nv12Compositor : IVideoCompositor
{
    public void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination)
    {
        if (destination.Length != Nv12Size.ByteCount(width, height))
            throw new ArgumentException("The destination must hold one NV12 frame.", nameof(destination));
        foreach (VideoLayer layer in layers)
            ValidateLayer(layer, destination);

        int lumaSize = width * height;
        destination[..lumaSize].Fill(16);
        destination[lumaSize..].Fill(128);
        foreach (VideoLayer layer in layers)
        {
            if (layer.Opacity == 0)
                continue;

            int left = Math.Max(layer.X, 0);
            int top = Math.Max(layer.Y, 0);
            int right = (int)Math.Min((long)layer.X + layer.DrawWidth, width);
            int bottom = (int)Math.Min((long)layer.Y + layer.DrawHeight, height);
            if (left >= right || top >= bottom)
                continue;

            if (left == 0 && top == 0 && right == width && bottom == height &&
                layer.X == 0 && layer.Y == 0 && layer.Width == width && layer.Height == height &&
                layer.DrawWidth == width && layer.DrawHeight == height && layer.Opacity == 255 && layer.Alpha.IsEmpty && layer.CornerRadius == 0)
            {
                layer.Pixels.Span.CopyTo(destination);
                continue;
            }
            DrawLayer(layer, width, lumaSize, destination, left, top, right, bottom);
        }
    }

    internal static void ValidateLayer(VideoLayer layer, Span<byte> destination, bool hlg = false)
    {
        int bytes = Nv12Size.ByteCount(layer.Width, layer.Height);
        if (layer.Format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.Nv12Bt709 or
            VideoLayerFormat.P010HlgBt2020 or VideoLayerFormat.Nv12SrgbBt601) ||
            (!hlg && layer.Format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.Nv12SrgbBt601)) ||
            layer.Pixels.Length != (layer.Format == VideoLayerFormat.P010HlgBt2020 ? checked(bytes * 2) : bytes) ||
            layer.DrawWidth <= 0 || layer.DrawHeight <= 0 ||
            ((layer.X | layer.Y | layer.DrawWidth | layer.DrawHeight) & 1) != 0)
            throw new ArgumentException("Invalid video layer format, geometry or buffer.", nameof(layer));
        if (!layer.Alpha.IsEmpty && layer.Alpha.Length != layer.Width * layer.Height)
            throw new ArgumentException("The alpha plane must contain one byte per source pixel.", nameof(layer));
        if (!destination.IsEmpty && (Graphics.GpuPlaybackDecoderFactory.Overlaps(layer.Pixels, destination) || layer.Alpha.Span.Overlaps(destination)))
            throw new ArgumentException("Input and output video buffers must be separate.", nameof(destination));
    }

    private static void DrawLayer(VideoLayer layer, int canvasWidth, int canvasLumaSize,
        Span<byte> canvas, int left, int top, int right, int bottom)
    {
        ReadOnlySpan<byte> source = layer.Pixels.Span;
        ReadOnlySpan<byte> alpha = layer.Alpha.Span;
        float radius = layer.EffectiveRadius;
        int w = layer.MaskWidth, h = layer.MaskHeight;
        // Match the even-aligned centering used by ScreenPlacement.AspectFill.
        int originX = layer.X - ((w - layer.DrawWidth) / 2 & ~1);
        int originY = layer.Y - ((h - layer.DrawHeight) / 2 & ~1);
        if (radius > 0 && layer.ClipSize != default)
        {
            left = Math.Max(left, originX);
            top = Math.Max(top, originY);
            right = (int)Math.Min(right, (long)originX + w);
            bottom = (int)Math.Min(bottom, (long)originY + h);
            if (left >= right || top >= bottom) return;
        }
        int edge = (int)MathF.Ceiling(radius);
        for (int y = top; y < bottom; y++)
        {
            int sourceY = Scale(y, layer.Y, layer.Height, layer.DrawHeight);
            int sourceRow = sourceY * layer.Width;
            int canvasRow = y * canvasWidth;
            int v = y - originY;
            bool cornerRow = edge > 0 && (v < edge || v >= h - edge);
            for (int x = left; x < right; x++)
            {
                int sourceX = Scale(x, layer.X, layer.Width, layer.DrawWidth);
                int target = canvasRow + x;
                int pixel = sourceRow + sourceX;
                int coverage = alpha.IsEmpty ? 255 : alpha[pixel];
                if (cornerRow)
                    coverage = RoundedAlpha(coverage, x - originX, v, w, h, radius);
                int opacity = coverage == 255 ? layer.Opacity : CombineAlpha(coverage, layer.Opacity);
                canvas[target] = Blend(canvas[target], source[pixel], opacity);
            }
        }

        int sourceLumaSize = layer.Width * layer.Height;
        for (int y = top; y < bottom; y += 2)
        {
            int sourceY = Scale(y, layer.Y, layer.Height, layer.DrawHeight) / 2;
            int sourceRow = sourceLumaSize + sourceY * layer.Width;
            int canvasRow = canvasLumaSize + y / 2 * canvasWidth;
            int v = y - originY;
            bool cornerRow = edge > 0 && (v < edge || v + 1 >= h - edge);
            for (int x = left; x < right; x += 2)
            {
                int x0 = Scale(x, layer.X, layer.Width, layer.DrawWidth);
                int sourceX = x0 & ~1;
                int target = canvasRow + x;
                int opacity = layer.Opacity;
                if (!alpha.IsEmpty || cornerRow)
                {
                    int a = 255, b = 255, c = 255, d = 255;
                    if (!alpha.IsEmpty)
                    {
                        int x1 = Scale(x + 1, layer.X, layer.Width, layer.DrawWidth);
                        int y0 = Scale(y, layer.Y, layer.Height, layer.DrawHeight) * layer.Width;
                        int y1 = Scale(y + 1, layer.Y, layer.Height, layer.DrawHeight) * layer.Width;
                        (a, b, c, d) = (alpha[y0 + x0], alpha[y0 + x1], alpha[y1 + x0], alpha[y1 + x1]);
                    }
                    if (cornerRow)
                    {
                        int u = x - originX;
                        a = RoundedAlpha(a, u, v, w, h, radius);
                        b = RoundedAlpha(b, u + 1, v, w, h, radius);
                        c = RoundedAlpha(c, u, v + 1, w, h, radius);
                        d = RoundedAlpha(d, u + 1, v + 1, w, h, radius);
                    }
                    int average = (a + b + c + d + 2) / 4;
                    opacity = CombineAlpha(average, layer.Opacity);
                }
                canvas[target] = Blend(canvas[target], source[sourceRow + sourceX], opacity);
                canvas[target + 1] = Blend(canvas[target + 1], source[sourceRow + sourceX + 1], opacity);
            }
        }
    }

    // Evaluate the edge at destination pixel centers, before averaging alpha for NV12 chroma.
    internal static int RoundedAlpha(int alpha, int x, int y, int width, int height, float radius)
    {
        float dx = radius - (Math.Min(x, width - 1 - x) + 0.5f);
        float dy = radius - (Math.Min(y, height - 1 - y) + 0.5f);
        if (dx <= 0 || dy <= 0) return alpha;
        float coverage = Math.Clamp(radius + 0.5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
        return (int)(alpha * coverage + 0.5f);
    }

    private static int Scale(int position, int origin, int input, int output) =>
        (int)(((long)position - origin) * input / output);

    private static int CombineAlpha(int alpha, int opacity) => (alpha * opacity + 127) / 255;

    private static byte Blend(byte background, byte foreground, int opacity) =>
        (byte)((background * (255 - opacity) + foreground * opacity + 127) / 255);
}

internal static class Nv12Size
{
    public static int ByteCount(int width, int height)
    {
        if (width <= 0 || height <= 0 || ((width | height) & 1) != 0)
            throw new ArgumentException("NV12 width and height must be positive and even.");
        return checked((int)((long)width * height * 3 / 2));
    }
}
