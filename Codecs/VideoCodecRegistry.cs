#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif
using System.Collections.Frozen;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Delivers a decoded video frame and its presentation timing.</summary>
/// <remarks>The receiver can retain the frame. The decoder must not reuse or mutate its backing memory.</remarks>
public delegate void VideoDecoderOutput(ScreenFrame frame, TimeSpan presentationTime, TimeSpan duration);

/// <summary>A decoder owned by one processing thread. Output is synchronous.</summary>
/// <remarks>Call Create, Push, Reset, Drain and Dispose on the same thread. Media Foundation requires an MTA thread.</remarks>
public interface IVideoDecoder : IDisposable
{
    /// <summary>Decodes an access unit. The input span is valid only for this call.</summary>
    void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null);

    /// <summary>Discards delayed output and prepares for input after a discontinuity.</summary>
    void Reset();

    /// <summary>Emits delayed frames at end of input.</summary>
    void Drain();
}

// Optional for decoders that poll asynchronous hardware during shutdown.
internal interface ICancellableVideoDecoder : IVideoDecoder
{
    void Drain(CancellationToken cancellationToken);
}

internal static class VideoDecoderExtensions
{
    internal static void Drain(this IVideoDecoder decoder, CancellationToken cancellationToken)
    {
        if (decoder is ICancellableVideoDecoder cancellable) cancellable.Drain(cancellationToken);
        else decoder.Drain();
    }
}

/// <summary>Describes and creates independent video decoders. Implementations must be safe to share.</summary>
public interface IVideoDecoderFactory
{
    string Identifier { get; }
    IReadOnlyCollection<VideoStreamCodec> Codecs { get; }
    /// <summary>Reports whether this factory is eligible in the current environment; native setup can still fail.</summary>
    bool IsAvailable(VideoStreamCodec codec);
    IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output);
}

/// <summary>Immutable metadata captured when a decoder factory is registered.</summary>
public sealed record VideoDecoderFactoryInfo(string Identifier, IReadOnlySet<VideoStreamCodec> Codecs);

/// <summary>Selects video encoder and decoder factories independently from transport format support.</summary>
public sealed partial class VideoCodecRegistry
{
#if WINDOWS
    /// <summary>Optional shared D3D11 device for automatic HEVC and AV1 HLG playback.
    /// Explicit decoder selections take precedence. Keep it alive until playback ends.</summary>
    public Mixer.Graphics.DxgiVideoDevice? HlgPlaybackDevice { get; init; }
#endif

    /// <summary>Packed byte budget for each automatic native HLG decoder, excluding
    /// driver pools and external references. Always keeps the latest image.</summary>
    public int HlgMaximumRetainedBytes
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    } = Mixer.Graphics.GpuPlaybackDecoderFactory.DefaultHlgMaximumRetainedBytes;

    /// <summary>Per-input factory for Enhanced RTMP HLG only. Supply the desired HEVC or AV1
    /// route before connecting. SDR registration and other formats keep their existing defaults.</summary>
    public IVideoDecoderFactory? HlgDecoder { get; init; }

    internal IVideoDecoderFactory? HlgFactory(VideoStreamCodec codec) =>
        HlgDecoder is { } factory && factory.Codecs.Contains(codec) ? factory : null;

    private sealed record Entry(VideoDecoderFactoryInfo Info, IVideoDecoderFactory Factory);

    /// <summary>The registry used by SDK playback unless an application supplies another registry.</summary>
    public static VideoCodecRegistry Shared { get; } = new();

    private readonly object gate = new();
    private Entry[] entries = [];

    /// <summary>Explicit decoder registrations in priority order.</summary>
    public IReadOnlyList<VideoDecoderFactoryInfo> Factories =>
        Volatile.Read(ref entries).Select(entry => entry.Info).ToArray();

    /// <summary>Returns a snapshot of the distinct codecs declared by default and registered video factories.</summary>
    /// <remarks>
    /// Built-in encoders and decoders come first in declaration order, then additional registered codecs
    /// in enum order. This does not probe native support or guarantee that a session can be created.
    /// </remarks>
    public IReadOnlyList<VideoStreamCodec> GetCodecs()
    {
        // Capture both copy-on-write registration arrays at the same point in time.
        IEnumerable<VideoStreamCodec> registered;
        lock (gate)
            registered = encoders.RegisteredCodecs.Concat(entries.SelectMany(entry => entry.Info.Codecs));

        var seen = new HashSet<VideoStreamCodec>();
        return SoftwareVideoCodecs.DeclaredCodecs
            .Concat(registered.Order())
            .Where(seen.Add).ToList().AsReadOnly();
    }

    /// <summary>Registers a factory for subsequent decoder creation. First available registration wins.</summary>
    public void Register(IVideoDecoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        string identifier = factory.Identifier;
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var codecs = factory.Codecs.ToFrozenSet();
        if (codecs.Count == 0 || codecs.Any(codec => !Enum.IsDefined(codec)))
            throw new ArgumentException("A video decoder factory must declare supported video codecs.", nameof(factory));

        lock (gate)
        {
            if (
#if !WINDOWS
                identifier == "video-toolbox-file" ||
#endif
                identifier is "libvpx" or "libaom" or "openh264" or "linux-software" or "macos-software" ||
                SoftwareVideoCodecs.Decoders.Any(factory => factory.Identifier == identifier) || entries.Any(entry => entry.Info.Identifier == identifier))
                throw new ArgumentException($"Video decoder factory '{identifier}' is already registered or reserved.", nameof(factory));
            Volatile.Write(ref entries, [.. entries, new(new(identifier, codecs), factory)]);
        }
    }

    internal bool HasRegisteredDecoder(VideoStreamCodec codec) =>
        Volatile.Read(ref entries).Any(entry => entry.Info.Codecs.Contains(codec) && entry.Factory.IsAvailable(codec));

    internal IVideoDecoder? TryCreateRegisteredDecoder(VideoStreamCodec codec, VideoDecoderOutput output,
        string? factoryIdentifier = null) => TryCreateRegisteredDecoder(codec, output, factoryIdentifier, out _);

    internal IVideoDecoder? TryCreateRegisteredDecoder(VideoStreamCodec codec, VideoDecoderOutput output,
        string? factoryIdentifier, out string? registration)
    {
        foreach (var entry in Volatile.Read(ref entries))
        {
            if ((factoryIdentifier is null || entry.Info.Identifier == factoryIdentifier) && entry.Info.Codecs.Contains(codec))
            {
                registration = entry.Info.Identifier;
                if (entry.Factory.IsAvailable(codec)) return entry.Factory.Create(codec, output);
            }
        }
        registration = null;
        return null;
    }

    internal IVideoDecoder CreateFileDecoder(VideoStreamCodec codec, VideoDecoderOutput output)
    {
#if !WINDOWS
        // Prefer registered factories as for live inputs, but keep the file-specific
        // reordering window for the default macOS H.264 decoder.
        if (OperatingSystem.IsMacOS() && codec == VideoStreamCodec.H264AnnexB)
            return TryCreateRegisteredDecoder(codec, output) ??
                new VideoToolbox.VideoToolboxFileDecoderFactory().Create(codec, output);
#endif
        return CreateDecoder(codec, output);
    }

    /// <summary>
    /// Creates a decoder. Without an explicit identifier, uses registration order and then
    /// automatic hardware selection with startup fallback for H.264, HEVC and AV1.
    /// Errors from registered or explicitly selected factories propagate.
    /// </summary>
    public IVideoDecoder CreateDecoder(VideoStreamCodec codec, VideoDecoderOutput output, string? factoryIdentifier = null) =>
        CreateDecoder(codec, output, factoryIdentifier, out _);

    internal IVideoDecoder CreateDecoder(VideoStreamCodec codec, VideoDecoderOutput output, string? factoryIdentifier,
        out string? provider)
    {
        ArgumentNullException.ThrowIfNull(output);
        var registered = TryCreateRegisteredDecoder(codec, output, factoryIdentifier, out provider);
        if (registered != null) return registered;
        if (factoryIdentifier == null &&
            (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB ||
             codec == VideoStreamCodec.Av1 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())))
        {
            var decoder = new AutomaticVideoDecoder(codec, PlaybackCandidates(codec, hlg: false),
                codec == VideoStreamCodec.Av1 ? SoftwareAv1 : send => CreateBuiltInDecoder(codec, send, null), output,
                hlg: false, DecoderSelectionProgress);
            provider = decoder.Provider;
            return decoder;
        }
#if !WINDOWS
        if (factoryIdentifier == null && codec == VideoStreamCodec.Av1 && OperatingSystem.IsMacOS())
        {
            // Record the attempted route inside the probe. The native capability check itself can fail.
            provider = "VideoToolbox";
            if (VideoToolbox.VideoToolboxAv1Decoder.HardwareFailure is not { } failure)
            {
                if (SdrBudget(codec) is int budget && Mixer.Graphics.AppleVideoFrame.IsSupported)
                    return new Mixer.Graphics.GpuPlaybackDecoderFactory(codec)
                    {
                        MaximumRetainedBytes = budget, Av1SelectionProgress = DecoderSelectionProgress
                    }.Create(codec, output);
                return new VideoToolbox.VideoToolboxAv1Decoder(output) { SelectionProgress = DecoderSelectionProgress };
            }
            provider = null;
            if (DecoderSelectionProgress != null)
                new VideoCodecSelection(codec, false).Reject("video-toolbox", failure).Report(DecoderSelectionProgress);
            return CreateBuiltInDecoder(codec, output, null);
        }
        // File buffering is opt-in; never change the live receiver's default latency.
        if (factoryIdentifier == "video-toolbox-file")
            return new VideoToolbox.VideoToolboxFileDecoderFactory().Create(codec, output);
#endif
        return CreateBuiltInDecoder(codec, output, factoryIdentifier);
    }

    private static IVideoDecoder CreateBuiltInDecoder(VideoStreamCodec codec, VideoDecoderOutput output, string? factoryIdentifier)
    {
        foreach (var factory in SoftwareVideoCodecs.Decoders)
        {
            if ((factoryIdentifier is null || factory.Identifier == factoryIdentifier) && factory.IsAvailable(codec))
                return factory.Create(codec, output);
        }
        throw new NotSupportedException(factoryIdentifier is null
            ? $"No available decoder for {codec}."
            : $"Video decoder factory '{factoryIdentifier}' is unavailable for {codec}.");
    }
}
