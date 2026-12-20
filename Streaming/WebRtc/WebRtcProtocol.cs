using HaishinKit.Streaming.WebRtc;

namespace HaishinKit.Streaming;

/// <summary>Enables WebRTC sessions on a registry.</summary>
public static class WebRtcProtocol
{
    private static readonly Provider Instance = new();

    public static StreamSessionRegistry UseWebRtc(this StreamSessionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.AddProtocol("http", Instance);
        registry.AddProtocol("https", Instance);
        return registry;
    }

    private sealed class Provider : IStreamProtocol
    {
        public void ValidateEncoding(Mixer.MediaMixerEncoding encoding)
        {
            if (encoding.VideoCodec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9) ||
                encoding.AudioCodec != AudioStreamCodec.Opus || encoding.MaxBFrames != 0)
                throw new NotSupportedException("WHIP requires H.264, VP8 or VP9 without B-frames and with Opus.");
        }

        public IStreamSession CreatePublisher(string destination, string? bearerToken) =>
            WhipStreamSession.TryGetEndpoint(destination, out Uri? url) && url is not null
                ? new WhipStreamSession(url, bearerToken)
                : throw new ArgumentException("Invalid WebRTC destination.", nameof(destination));

        public StreamSession CreatePlayback(string destination, PlaybackRequest request)
        {
            if (!WhipStreamSession.TryGetEndpoint(destination, out Uri? whep) || whep is null)
                throw new ArgumentException("Invalid WHEP destination.", nameof(destination));
            if (request.Tracks != default) throw new NotSupportedException("WHEP playback does not expose independent track IDs.");
            var servers = request.IceServers?.ToArray();
            return new StreamSession(async (transferOwnership, getObserver, _, token) =>
            {
                var input = await WhepPlayback.ConnectAsync(whep, request.VideoCodec, request.BearerToken, servers, token,
                    transferOwnership, getObserver, request.VideoCodecs)
                    .ConfigureAwait(false);
                return (input, input.Completion);
            });
        }
    }
}
