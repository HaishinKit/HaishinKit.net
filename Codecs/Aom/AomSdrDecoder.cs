using HaishinKit.Streaming;
using static HaishinKit.Codecs.Aom.AomDecoderNative;

namespace HaishinKit.Codecs.Aom;

// Windows software fallback for automatic SDR AV1 playback. Each push consumes
// the displayable images before libaom invalidates their planar storage.
internal sealed unsafe class AomSdrDecoder(VideoDecoderOutput output) : IVideoDecoder
{
    private readonly SoftwareSdrOutput sdr = new(output);
    private nint decoder = Open();
    private SoftwareDecoderInput input;
    private DecodedFrameDuration duration;

    private static nint Open()
    {
        var result = hkaom_decoder_create();
        return result != 0 ? result : throw new IOException("Unable to initialize the AV1 decoder.");
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? decodeTime = null)
    {
        input.EnsureActive(this);
        fixed (byte* packet = data)
            if (data.IsEmpty || hkaom_decoder_push(decoder, packet, (uint)data.Length) != 0)
                throw new InvalidDataException("Invalid AV1 access unit.");

        byte** planes = stackalloc byte*[3];
        int* strides = stackalloc int[3];
        var current = decoder;
        while (decoder == current)
        {
            int result = hkaom_decoder_next_frame(decoder, out int width, out int height, planes, strides,
                out int fullRange, out int matrix);
            if (result == 0) return;
            if (result < 0 || width < 1 || height < 1)
                throw new NotSupportedException("AV1 playback requires 8-bit 4:2:0 with BT.601, BT.709 or unspecified matrix.");
            sdr.Deliver(sdr.Pack420(width, height, planes, strides, fullRange != 0, matrix == 1),
                pts, duration.Next(pts));
        }
    }

    public void Drain() => input.BeginDrain(this);

    public void Reset()
    {
        input.EnsureOpen(this);
        var replacement = Open();
        hkaom_decoder_destroy(decoder);
        decoder = replacement;
        duration = default;
        input = default;
    }

    public void Dispose()
    {
        if (!input.TryDispose()) return;
        hkaom_decoder_destroy(decoder);
        decoder = 0;
    }
}

internal sealed class AomSdrDecoderFactory : IVideoDecoderFactory
{
    public string Identifier => "libaom";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; } = [VideoStreamCodec.Av1];

    // Let P/Invoke honor an application resolver when opening the actual decoder.
    public bool IsAvailable(VideoStreamCodec codec) => OperatingSystem.IsWindows() && codec == VideoStreamCodec.Av1;

    internal static bool CanAdvertiseSdr() => OperatingSystem.IsWindows() &&
        NativeBridgeProbe.Inspect(NativeLibraryNames.Aom, typeof(AomSdrDecoder).Assembly,
            static bridge => bridge.HasExports(nameof(hkaom_decoder_next_frame)));

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        IsAvailable(codec) ? new AomSdrDecoder(output) : throw new NotSupportedException("AV1 playback requires hkaom.");
}
