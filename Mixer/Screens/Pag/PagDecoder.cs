namespace HaishinKit.Mixer.Screens.Pag;

/// <summary>Size-limited PAG preview sampled by elapsed time on the caller's worker thread.</summary>
public sealed class PagDecoder : IDisposable
{
    private readonly PagFrameSource source;
    private int previous = -1;
    private bool disposed;

    public PagDecoder(string path, string? cacheDirectory = null)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 4 or > 16777216) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        source = PagFrameSource.Open(bytes, maxFrameRate: 12, maxSourceDimension: 4096, maxDimension: 640,
            cacheDirectory: cacheDirectory ?? Path.Combine(Path.GetTempPath(), "HaishinKit", "PAG"));
    }

    public ScreenFrame? Next(double seconds)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int index = (int)(seconds * source.FrameRate % source.FrameCount);
        if (index == previous) return null;
        try
        {
            var frame = source.GetFrame(index);
            previous = index;
            return frame;
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidDataException("Cannot decode PAG preview frame.", error);
        }
    }

    public void Dispose()
    {
        disposed = true;
        source.Dispose();
    }
}
