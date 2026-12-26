using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

internal interface IEncoderTargetBitrate
{
    int TargetBitrate { get; }
}

internal interface IRtmpPlaybackDecoder
{
    bool RtmpPlayback { set; }

    // New RTMP receivers offer their queue only to the built-in provider.
    // Older providers continue to use the original color-converting callback.
    void BindRtmpOutput(Playback.DecodedMediaPlayback playback, (bool FullRange, bool Bt709)? vp8Color) { }
}

// Providers join the SDK defaults, after application registrations and automatic hardware
// selection. Publish a whole snapshot at once. No package lookup occurs on the frame path.
internal static class SoftwareVideoCodecs
{
    private sealed record Provider(IVideoEncoderFactory? Encoder, IVideoDecoderFactory? Decoder,
        IVideoDecoderFactory? HlgDecoder, IVideoEncoderFactory? HlgEncoder, Func<bool>? Probe);

    // Availability in just one direction must not change the public codec order.
    private static readonly VideoStreamCodec[] CodecOrder = [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB,
        VideoStreamCodec.Av1, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9];

    private sealed class Snapshot(Dictionary<VideoStreamCodec, Provider> providers)
    {
        internal readonly Dictionary<VideoStreamCodec, Provider> Providers = providers;
        internal readonly (string Identifier, IVideoEncoderFactory Factory)[] Encoders =
            SystemEncoders.Concat(Ordered(providers).Select(p => p.Encoder).OfType<IVideoEncoderFactory>())
                .Distinct().Select(f => (f.Identifier, f)).ToArray();
        internal readonly IVideoDecoderFactory[] Decoders =
            SystemDecoders.Concat(Ordered(providers).Select(p => p.Decoder).OfType<IVideoDecoderFactory>())
                .Distinct().ToArray();

        private static IEnumerable<Provider> Ordered(Dictionary<VideoStreamCodec, Provider> providers)
        {
            foreach (var codec in CodecOrder)
                if (providers.TryGetValue(codec, out var provider)) yield return provider;
        }
    }

#if WINDOWS
    private static readonly IVideoEncoderFactory[] SystemEncoders = [new MediaFoundation.MediaFoundationVideoEncoderFactory()];
    private static readonly IVideoDecoderFactory[] SystemDecoders = [new MediaFoundation.MediaFoundationVideoDecoderFactory()];
#else
    private static readonly IVideoEncoderFactory[] SystemEncoders = OperatingSystem.IsMacOS()
        ? [new VideoToolbox.VideoToolboxEncoderFactory()] : [];
    private static readonly IVideoDecoderFactory[] SystemDecoders = OperatingSystem.IsMacOS()
        ? [new VideoToolbox.VideoToolboxDecoderFactory()] : [];
#endif
    private static readonly object Gate = new();
    private static volatile Snapshot current = new([]);

    internal static void Register(ReadOnlySpan<VideoStreamCodec> codecs, IVideoEncoderFactory? encoder, IVideoDecoderFactory? decoder,
        IVideoDecoderFactory? hlgDecoder = null, IVideoEncoderFactory? hlgEncoder = null, Func<bool>? probe = null)
    {
        lock (Gate)
        {
            // A provider owns a fixed set of formats. Publish VP8 and VP9 together.
            if (current.Providers.ContainsKey(codecs[0])) return;
            var providers = new Dictionary<VideoStreamCodec, Provider>(current.Providers);
            var provider = new Provider(encoder, decoder, hlgDecoder, hlgEncoder, probe);
            foreach (var codec in codecs) providers.Add(codec, provider);
            current = new(providers);
        }
    }

    internal static IEnumerable<VideoStreamCodec> DeclaredCodecs
    {
        get
        {
            var snapshot = current;
            return SystemEncoders.SelectMany(factory => factory.Codecs)
                .Concat(SystemDecoders.SelectMany(factory => factory.Codecs))
                .Concat(CodecOrder.Where(snapshot.Providers.ContainsKey));
        }
    }

    internal static IReadOnlyList<(string Identifier, IVideoEncoderFactory Factory)> Encoders => current.Encoders;
    internal static IVideoDecoderFactory[] Decoders => current.Decoders;
    internal static bool HasEncoder(VideoStreamCodec codec) =>
        current.Providers.GetValueOrDefault(codec)?.Encoder != null || SystemEncoders.Any(f => f.Codecs.Contains(codec));
    internal static IVideoEncoderFactory? HlgEncoder(VideoStreamCodec codec) => current.Providers.GetValueOrDefault(codec)?.HlgEncoder;
    internal static IVideoDecoderFactory? Decoder(VideoStreamCodec codec, bool hlg = false)
    {
        var provider = current.Providers.GetValueOrDefault(codec);
        return hlg ? provider?.HlgDecoder : provider?.Decoder;
    }

    internal static bool CanDecode(VideoStreamCodec codec)
    {
        var provider = current.Providers.GetValueOrDefault(codec);
        return provider?.Probe?.Invoke() ?? provider?.Decoder?.IsAvailable(codec) == true;
    }
}
