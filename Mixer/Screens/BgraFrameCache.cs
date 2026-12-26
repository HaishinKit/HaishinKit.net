namespace HaishinKit.Mixer.Screens;

// Single producer, fixed geometry and alpha convention for the lifetime of a source.
// Only the comparison buffer is overwritten. Published planes may still be in use.
internal sealed class BgraFrameCache(int width, int height, int stride,
    Func<ReadOnlySpan<byte>, int, int, int, ScreenFrame> convert)
{
    // Covers 1080p, but avoids doubling BGRA storage for large full-size PAG files.
    const int MaxBytes = 8 * 1024 * 1024;
    readonly int rowBytes = checked(width * 4);
    byte[]? snapshot;
    internal ScreenFrame? Latest { get; private set; }

    internal ScreenFrame GetFrame(ReadOnlySpan<byte> source)
    {
        if (Latest != null && snapshot != null && Matches(source, snapshot)) return Latest;

        var frame = convert(source, width, height, stride);
        if ((long)rowBytes * height <= MaxBytes)
        {
            snapshot ??= new byte[rowBytes * height];
            if (rowBytes == stride) source[..snapshot.Length].CopyTo(snapshot);
            else
            {
                for (int y = 0; y < height; y++)
                    source.Slice(y * stride, rowBytes).CopyTo(snapshot.AsSpan(y * rowBytes));
            }
        }
        return Latest = frame;
    }

    bool Matches(ReadOnlySpan<byte> source, byte[] previous)
    {
        if (rowBytes == stride) return source[..previous.Length].SequenceEqual(previous);
        for (int y = 0; y < height; y++)
            if (!source.Slice(y * stride, rowBytes).SequenceEqual(previous.AsSpan(y * rowBytes, rowBytes)))
                return false;
        return true;
    }
}
