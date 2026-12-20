using HaishinKit.Streaming.Srt;
using System.Net;
using HaishinKit.Codecs;
using HaishinKit.Playback;
using static HaishinKit.Streaming.StreamSessionFactory;

namespace HaishinKit.Streaming;

/// <summary>Enables SRT sessions on a registry.</summary>
public static class SrtProtocol
{
    private static readonly Provider Instance = new();

    public static StreamSessionRegistry UseSrt(this StreamSessionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.AddProtocol("srt", Instance);
        return registry;
    }

    private sealed class Provider : ISrtProtocol
    {
        public void ValidateEncoding(Mixer.MediaMixerEncoding encoding)
        {
            if (encoding.VideoCodec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB))
                throw new NotSupportedException("SRT requires H.264 or HEVC.");
        }

        public IStreamSession CreatePublisher(string destination, string? bearerToken) =>
            SrtStreamSession.TryGetDestination(destination, out string url)
                ? new SrtStreamSession(url)
                : throw new ArgumentException("Invalid SRT destination.", nameof(destination));

        public StreamSession CreatePlayback(string destination, PlaybackRequest request)
        {
            return new StreamSession((_, getObserver, reportLocalEndpoint, token) =>
            {
                var input = new SrtListener(request.VideoCodecs ?? VideoCodecRegistry.Shared)
                {
                    VideoTrackId = request.Tracks.VideoTrackId, AudioTrackId = request.Tracks.AudioTrackId,
                    GetPlaybackObserver = getObserver, UseManualAudioClock = true
                };
                return ConnectInputAsync(input, ready =>
                {
                    input.Play(destination, request.SrtOptions ?? new SrtCallerOptions(), useNativeTransport: true, ready, reportLocalEndpoint);
                    return input.PlaybackWorker;
                }, () => input.PlaybackError, token);
            }, PlaybackCatchUpPolicy.MissingStartupAudio);
        }

        public StreamSession Listen(IPAddress address, int port, StreamTrackSelection tracks,
            SrtListenerOptions? options = null, string? passphrase = null, int keyLength = 16,
            VideoCodecRegistry? videoCodecs = null) =>
            new((_, getObserver, reportLocalEndpoint, token) =>
            {
                var input = new SrtListener(videoCodecs ?? VideoCodecRegistry.Shared)
                {
                    VideoTrackId = tracks.VideoTrackId, AudioTrackId = tracks.AudioTrackId,
                    GetPlaybackObserver = getObserver, UseManualAudioClock = true
                };
                return ConnectInputAsync(input, ready =>
                {
                    input.Start(address, port, options ?? new(), passphrase, keyLength, endpoint =>
                    {
                        reportLocalEndpoint(endpoint, true);
                        ready.TrySetResult();
                    });
                    return input.PlaybackWorker;
                }, () => input.PlaybackError, token);
            }, PlaybackCatchUpPolicy.MissingStartupAudio);
    }
}
