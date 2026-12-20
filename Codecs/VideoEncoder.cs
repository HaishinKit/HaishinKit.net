#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>NV12 geometry, timing, and target bitrate for a video encoder.</summary>
public sealed record VideoEncoderSettings(int Width, int Height, int FrameRate, int Bitrate)
{
    /// <summary>Maximum group of pictures size in frames, when requested.</summary>
    public uint? GopSize { get; init; }

    /// <summary>Requested maximum number of consecutive B-frames. Zero keeps the encoder default.</summary>
    /// <remarks>Values 1 through 16 require an explicit factory from CodecCapabilities.GetBFrameEncoder
    /// or a registered MediaFoundationDxgiEncoderFactory selected by its identifier.
    /// Match VideoStreamFormat.MaxBFrames for RTMP or PTS-only SRT.
    /// For SRT with explicit DTS, leave VideoStreamFormat.MaxBFrames at zero and rebase
    /// both tracks to a common nonnegative timeline.</remarks>
    public int MaxBFrames { get; init; }

    /// <summary>Requested AVC profile and level numbers, for example 100 and 41.</summary>
    public int? H264Profile { get; init; }
    public uint? H264Level { get; init; }
}

/// <summary>Encodes tightly packed NV12 frames on one processing thread.</summary>
public interface IVideoEncoder : IDisposable
{
    /// <summary>Returns decoder configuration for the encoded format, if available.</summary>
    byte[]? ReadSequenceHeader();

    /// <summary>Returns independently owned compressed samples. Timing is in 100-nanosecond ticks.</summary>
    IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration);

    /// <summary>Ends input and returns any remaining compressed samples.</summary>
    IReadOnlyList<EncodedSample> Drain();

    /// <summary>Applies a bitrate and returns the resulting target in bits per second.</summary>
    int SetTargetBitrate(int bitrate);

    /// <summary>Requests a keyframe for the next input.</summary>
    void RequestKeyFrame();
}

/// <summary>Describes and creates independent video encoders. Factories must be safe to share.</summary>
public interface IVideoEncoderFactory
{
    string Identifier { get; }
    IReadOnlyCollection<VideoStreamCodec> Codecs { get; }
    bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings);
    IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings);
}

public sealed partial class VideoCodecRegistry
{
    private static readonly HashSet<string> BuiltInEncoderIdentifiers = new(StringComparer.Ordinal)
    {
        "media-foundation", "video-toolbox", "libvpx", "libaom", "openh264", "linux-software", "macos-software"
    };
    private readonly EncoderFactories<VideoStreamCodec, VideoEncoderSettings, IVideoEncoderFactory, IVideoEncoder> encoders = new();

    // A GPU-capable output can predate registration of its optional P010 fallback.
    internal VideoStreamCodec? DeferredHlgCodec { get; set; }

    private IReadOnlyList<(string Identifier, IVideoEncoderFactory Factory)> DefaultEncoders(VideoStreamCodec codec)
    {
        if (!IsHlgOutput) return SoftwareVideoCodecs.Encoders;
        if (DeferredHlgCodec == codec && SoftwareVideoCodecs.HlgEncoder(codec) is { } fallback)
            return [(fallback.Identifier, fallback)];
        return [];
    }

    internal bool IsHardwareEncoder(string registration) =>
        encoders.Find(registration) is { } factory && CodecCapabilities.IsHardwareEncoder(factory);

    /// <summary>Registers an encoder factory. The first eligible registration wins.</summary>
    public void RegisterEncoder(IVideoEncoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        encoders.Register(factory, factory.Identifier, factory.Codecs, BuiltInEncoderIdentifiers);
    }

    /// <summary>Creates an encoder. With an identifier, only that factory is considered.</summary>
    public IVideoEncoder CreateEncoder(VideoStreamCodec codec, VideoEncoderSettings settings, string? factoryIdentifier = null) =>
        CreateEncoder(codec, settings, factoryIdentifier, out _);

    internal IVideoEncoder CreateEncoder(VideoStreamCodec codec, VideoEncoderSettings settings, string? factoryIdentifier,
        out string? registration)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.FrameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Bitrate);
        ArgumentOutOfRangeException.ThrowIfNegative(settings.MaxBFrames, nameof(settings.MaxBFrames));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(settings.MaxBFrames, 16, nameof(settings.MaxBFrames));
        if (codec != VideoStreamCodec.H264AnnexB && (settings.H264Profile != null || settings.H264Level != null))
            throw new NotSupportedException("H.264 profile and level options require an H.264 encoder.");
        if (settings.MaxBFrames > 0)
        {
            // Reordered output requires compatible transport timing. Never silently pick another encoder.
            var routeIdentifier = factoryIdentifier;
#if WINDOWS
            // A device-bound DXGI factory uses the same controls as the standard
            // MFT. Keep the actual selection explicit, even on host fallback.
            if (factoryIdentifier == MediaFoundationDxgiEncoderFactory.FactoryIdentifier &&
                encoders.Find(factoryIdentifier) is MediaFoundationDxgiEncoderFactory)
                routeIdentifier = "media-foundation";
#endif
            var hardware = routeIdentifier switch
            {
                "video-toolbox-hardware" => "video-toolbox",
                "media-foundation-nvenc" => "nvenc",
                "media-foundation-hardware" => "media-foundation",
                "nvenc" or "vaapi" => routeIdentifier,
                _ => null
            };
            if (CodecCapabilities.GetBFrameEncoder(codec, hardware) is not { } route ||
                route.FactoryIdentifier != routeIdentifier || settings.MaxBFrames > route.MaxBFrames)
                throw new NotSupportedException("B-frames require an explicitly selected compatible encoder.");
            if (codec == VideoStreamCodec.H264AnnexB && settings.H264Profile == 66)
                throw new NotSupportedException("H.264 Baseline does not support B-frames.");
        }
        return encoders.Create(codec, settings, factoryIdentifier, static (f, c, s) => f.IsAvailable(c, s),
            static (f, c, s) => f.Create(c, s), DefaultEncoders(codec), out registration);
    }
}
