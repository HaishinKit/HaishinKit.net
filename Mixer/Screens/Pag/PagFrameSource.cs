namespace HaishinKit.Mixer.Screens.Pag;

/// <summary>Decodes a PAG animation into immutable mixer frames. The caller owns scheduling.</summary>
/// <remarks>Read and dispose on a single owner thread. Frame dimensions are padded to even pixels for NV12.</remarks>
public sealed class PagFrameSource : IDisposable
{
    private readonly PagNative native = PagNative.Instance;
    private readonly PagHandle decoder;
    private readonly byte[] pixels;
    private readonly int stride;
    private int previousIndex = -1;
    private BgraFrameCache? frames;

    public int Width { get; }
    public int Height { get; }
    public int FrameCount { get; }
    public float FrameRate { get; }

    private PagFrameSource(PagHandle decoder, int maxDimension)
    {
        this.decoder = decoder;
        Width = native.Width(decoder);
        Height = native.Height(decoder);
        FrameCount = native.FrameCount(decoder);
        FrameRate = native.FrameRate(decoder);
        if (Width <= 0 || Height <= 0 || Width > maxDimension || Height > maxDimension ||
            FrameCount <= 0 || !float.IsFinite(FrameRate) || FrameRate <= 0)
            throw new InvalidDataException("libpag returned invalid animation dimensions or timing.");

        stride = checked((Width + (Width & 1)) * 4);
        pixels = new byte[checked(stride * (Height + (Height & 1)))];
    }

    /// <summary>Loads a size-limited animation. Very short clips may require decoding at their source rate.</summary>
    /// <remarks>A non-null cache directory configures the process-wide libpag cache.</remarks>
    public static PagFrameSource Open(byte[] data, float maxFrameRate, int maxSourceDimension,
        int maxDimension, string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!data.AsSpan().StartsWith("PAG"u8)) throw new InvalidDataException("Invalid PAG header.");
        if (!float.IsFinite(maxFrameRate) || maxFrameRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFrameRate));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSourceDimension);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDimension);
        var native = PagNative.Instance;
        if (cacheDirectory != null) native.ConfigureCache(cacheDirectory);
        using var file = LoadFile(data);
        var (width, height, rate) = native.Composition(file);
        if (width <= 0 || height <= 0 || width > maxSourceDimension || height > maxSourceDimension ||
            !float.IsFinite(rate) || rate <= 0)
            throw new InvalidDataException("Invalid PAG composition dimensions or timing.");

        float scale = Math.Min(1, (float)maxDimension / Math.Max(width, height));
        return Create(file, Math.Min(maxFrameRate, rate), scale, maxDimension, rate);
    }

    internal static PagFrameSource OpenFullSize(byte[] data, float rate)
    {
        using var file = LoadFile(data);
        return Create(file, rate, 1, int.MaxValue, null);
    }

    private static PagHandle LoadFile(byte[] data)
    {
        // An empty path disables libpag's path-keyed cache for bytes loaded by .NET.
        var file = PagNative.Instance.Load(data, (nuint)data.Length, "");
        if (!file.IsInvalid) return file;
        file.Dispose();
        throw new InvalidDataException("libpag could not load the PAG file.");
    }

    private static PagFrameSource Create(PagHandle file, float rate, float scale, int maxDimension, float? fallbackRate)
    {
        var native = PagNative.Instance;
        var decoder = native.Create(file, rate, scale);
        try
        {
            if (fallbackRate is float original && !decoder.IsInvalid && native.FrameCount(decoder) == 0)
            {
                decoder.Dispose();
                decoder = native.Create(file, original, scale);
            }
            if (decoder.IsInvalid)
                throw new InvalidDataException("libpag could not create a decoder for the PAG file.");
            return new PagFrameSource(decoder, maxDimension);
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    /// <summary>Returns the decoded frame, reusing the previous frame for consecutive reads of the same index.</summary>
    public ScreenFrame GetFrame(int index)
    {
        ObjectDisposedException.ThrowIf(decoder.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, FrameCount);
        if (index == previousIndex && frames?.Latest is { } previous) return previous;

        const int bgra8888 = 3, unpremultiplied = 3;
        if (!native.Read(decoder, index, pixels, (nuint)stride, bgra8888, unpremultiplied))
            throw new InvalidOperationException($"libpag could not decode frame {index}.");

        frames ??= new(Width, Height, stride, ScreenFrame.FromBgra32);
        var frame = frames.GetFrame(pixels);
        previousIndex = index;
        return frame;
    }

    public void Dispose()
    {
        decoder.Dispose();
        frames = null;
    }
}
