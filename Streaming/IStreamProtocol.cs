using System.Net;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Srt;

namespace HaishinKit.Streaming;

internal sealed record PlaybackRequest(StreamTrackSelection Tracks, string? BearerToken = null,
    VideoStreamCodec VideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? IceServers = null,
    SrtCallerOptions? SrtOptions = null, bool Hlg = false, VideoCodecRegistry? VideoCodecs = null,
    bool UseVulkanAv1 = false, bool WaitForPlayStart = true);

// Providers own URL validation and build a fresh transport for each connection attempt.
internal interface IStreamProtocol
{
    void ValidateEncoding(Mixer.MediaMixerEncoding encoding) { }
    IStreamSession CreatePublisher(string destination, string? bearerToken);
    StreamSession CreatePlayback(string destination, PlaybackRequest request);
}

internal interface IRtmpProtocol : IStreamProtocol
{
    StreamSession Listen(int port, StreamTrackSelection tracks, VideoCodecRegistry? videoCodecs,
        bool rtmpHlgPlayback, bool useVulkanAv1Decoder);
}

internal interface ISrtProtocol : IStreamProtocol
{
    StreamSession Listen(IPAddress address, int port, StreamTrackSelection tracks,
        SrtListenerOptions? options, string? passphrase, int keyLength, VideoCodecRegistry? videoCodecs);
}

internal interface IPlaybackStatus
{
    StreamPlaybackState PlaybackState { get; }
}

internal interface IPlaybackPreparation
{
    Task PrepareAsync(CancellationToken cancellation);
}

internal interface IMeteredVideoPublisher
{
    Task<bool> SendVideoCoreAsync(StreamSample sample, CancellationToken cancellation, TrackMeter? timedMeter);
}

internal interface IBoundPublisher
{
    bool HasConnectedPeer { get; }
    Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation, Action<IPEndPoint>? reportLocalEndpoint);
}

internal interface IPendingSession
{
    bool HasPendingSession { get; }
}
