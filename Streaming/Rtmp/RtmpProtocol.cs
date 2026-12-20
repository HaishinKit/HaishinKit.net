using HaishinKit.Streaming.Rtmp;
using System.Net;
using HaishinKit.Codecs;
using HaishinKit.Playback;
using static HaishinKit.Streaming.StreamSessionFactory;

namespace HaishinKit.Streaming;

/// <summary>Enables RTMP sessions on a registry.</summary>
public static class RtmpProtocol
{
    private static readonly Provider Instance = new();

    public static StreamSessionRegistry UseRtmp(this StreamSessionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.AddProtocol("rtmp", Instance);
        registry.AddProtocol("rtmps", Instance);
        return registry;
    }

    private sealed class Provider : IRtmpProtocol
    {
        public IStreamSession CreatePublisher(string destination, string? bearerToken) =>
            RtmpPublisher.TryGetDestination(destination, out string url)
                ? new RtmpStreamSession(url)
                : throw new ArgumentException("Invalid RTMP destination.", nameof(destination));

        public StreamSession CreatePlayback(string destination, PlaybackRequest request)
        {
            RtmpPublisher.ParsePlaybackUrl(destination);
            return new StreamSession((_, getObserver, _, token) =>
            {
                var input = new RtmpInput(request.VideoCodecs ?? VideoCodecRegistry.Shared)
                {
                    VideoTrackId = request.Tracks.VideoTrackId, AudioTrackId = request.Tracks.AudioTrackId,
                    HlgPlayback = request.Hlg, UseVulkanAv1Decoder = request.UseVulkanAv1,
                    GetPlaybackObserver = getObserver
                };
                return ConnectInputAsync(input, ready =>
                {
                    input.Play(destination, ready, token, request.WaitForPlayStart);
                    return input.PlaybackWorker;
                }, () => input.PlaybackError, token);
            }, PlaybackCatchUpPolicy.RepeatedPausedVideo);
        }

        public StreamSession Listen(int port, StreamTrackSelection tracks, VideoCodecRegistry? videoCodecs = null,
            bool rtmpHlgPlayback = false, bool useVulkanAv1Decoder = false) =>
            new((_, getObserver, reportLocalEndpoint, token) =>
            {
                var input = new RtmpInput(videoCodecs ?? VideoCodecRegistry.Shared)
                {
                    VideoTrackId = tracks.VideoTrackId, AudioTrackId = tracks.AudioTrackId,
                    HlgPlayback = rtmpHlgPlayback, UseVulkanAv1Decoder = useVulkanAv1Decoder,
                    GetPlaybackObserver = getObserver
                };
                return ConnectInputAsync(input, ready =>
                {
                    input.Listen(port, endpoint =>
                    {
                        reportLocalEndpoint(endpoint, true);
                        ready.TrySetResult();
                    }, token);
                    return input.PlaybackWorker;
                }, () => input.PlaybackError, token);
            }, PlaybackCatchUpPolicy.RepeatedPausedVideo);
    }
}
