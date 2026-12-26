namespace HaishinKit.Mixer.Video;

internal static class Nv12Color
{
    // Keep the original entry point for existing software codec packages.
    internal static unsafe Screens.ScreenFrame Pack420(int width, int height, byte** planes, int* strides,
        bool fullRange, bool bt709) => Pack420(width, height, planes, strides, fullRange, bt709, default);

    internal static unsafe Screens.ScreenFrame Pack420(int width, int height, byte** planes, int* strides,
        bool fullRange, bool bt709, Codecs.AutomaticVideoDecoder.HostOutput output)
    {
        // The mixer uses even NV12 dimensions. Extend the edge luma samples and
        // copy the decoder's ceiling-sized chroma planes without resampling.
        int paddedWidth = checked(width + (width & 1));
        int paddedHeight = checked(height + (height & 1));
        int luma = checked(paddedWidth * paddedHeight);
        byte[] nv12 = output.Rent(checked(luma + luma / 2));
        for (int y = 0; y < paddedHeight; y++)
        {
            Span<byte> row = nv12.AsSpan(y * paddedWidth, paddedWidth);
            int sourceY = Math.Min(y, height - 1);
            new ReadOnlySpan<byte>(planes[0] + sourceY * strides[0], width).CopyTo(row);
            if (paddedWidth != width)
                row[width] = row[width - 1];
        }
        for (int y = 0; y < paddedHeight / 2; y++)
        {
            Span<byte> row = nv12.AsSpan(luma + y * paddedWidth, paddedWidth);
            byte* u = planes[1] + y * strides[1];
            byte* v = planes[2] + y * strides[2];
            for (int x = 0; x < paddedWidth / 2; x++)
            {
                row[2 * x] = u[x];
                row[2 * x + 1] = v[x];
            }
        }
        ToLimitedBt601(nv12, paddedWidth, luma, fullRange, bt709);
        return new(nv12, paddedWidth, paddedHeight);
    }

    internal static void ToLimitedBt601(Span<byte> nv12, int width, int lumaLength, bool fullRange, bool bt709)
    {
        if (fullRange)
        {
            foreach (ref byte y in nv12[..lumaLength])
                y = (byte)(16 + (y * 219 + 127) / 255);
            foreach (ref byte chroma in nv12[lumaLength..])
                chroma = (byte)(16 + (chroma * 224 + 127) / 255);
        }
        if (!bt709)
            return;

        // BT.709 to BT.601 in studio-range sample units. Each chroma pair
        // contributes the same luma correction to its 2x2 sample block.
        for (int uv = lumaLength; uv < nv12.Length; uv += 2)
        {
            int cb = nv12[uv] - 128;
            int cr = nv12[uv + 1] - 128;
            int deltaY = (1627 * cb + 3141 * cr + 8192) >> 14;
            nv12[uv] = (byte)Math.Clamp(128 + ((16218 * cb - 1813 * cr + 8192) >> 14), 16, 240);
            nv12[uv + 1] = (byte)Math.Clamp(128 + ((-1187 * cb + 16112 * cr + 8192) >> 14), 16, 240);
            int chromaIndex = uv - lumaLength;
            int pixel = chromaIndex + chromaIndex / width * width;
            nv12[pixel] = (byte)Math.Clamp(nv12[pixel] + deltaY, 16, 235);
            nv12[pixel + 1] = (byte)Math.Clamp(nv12[pixel + 1] + deltaY, 16, 235);
            nv12[pixel + width] = (byte)Math.Clamp(nv12[pixel + width] + deltaY, 16, 235);
            nv12[pixel + width + 1] = (byte)Math.Clamp(nv12[pixel + width + 1] + deltaY, 16, 235);
        }
    }

    internal static void Bt601ToLimitedBt709(Span<byte> nv12, int width, int lumaLength)
    {
        // Convert limited-range BT.601 coefficients to limited-range BT.709.
        // A shared chroma pair contributes the same luma correction to its 2x2 block.
        for (int uv = lumaLength; uv < nv12.Length; uv += 2)
        {
            int cb = nv12[uv] - 128;
            int cr = nv12[uv + 1] - 128;
            int deltaY = (-1893 * cb - 3407 * cr + 8192) >> 14;
            nv12[uv] = (byte)Math.Clamp(128 + ((16689 * cb + 1878 * cr + 8192) >> 14), 16, 240);
            nv12[uv + 1] = (byte)Math.Clamp(128 + ((1230 * cb + 16799 * cr + 8192) >> 14), 16, 240);
            int chromaIndex = uv - lumaLength;
            int pixel = chromaIndex + chromaIndex / width * width;
            nv12[pixel] = (byte)Math.Clamp(nv12[pixel] + deltaY, 16, 235);
            nv12[pixel + 1] = (byte)Math.Clamp(nv12[pixel + 1] + deltaY, 16, 235);
            nv12[pixel + width] = (byte)Math.Clamp(nv12[pixel + width] + deltaY, 16, 235);
            nv12[pixel + width + 1] = (byte)Math.Clamp(nv12[pixel + width + 1] + deltaY, 16, 235);
        }
    }
}
