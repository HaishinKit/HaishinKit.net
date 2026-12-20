using System.Buffers;
using System.Diagnostics;
using HaishinKit.Codecs;

using static HaishinKit.Streaming.WebRtc.DataChannel;

namespace HaishinKit.Streaming.WebRtc;

/// <summary>Publishes H.264 Annex B, VP8 or VP9 with 48 kHz Opus to a WHIP endpoint.</summary>
public sealed class WhipStreamSession : IStreamSession, IConnectionStatisticsSource, IMixerPublisher,
    INegotiatedPublisher, IPendingSession
{
    bool IPendingSession.HasPendingSession => HasPendingSession;

    void IMixerPublisher.ConfigureMixer(bool useEncoderDecodeTime, Func<byte[]>? h264Probe,
        IReadOnlyDictionary<byte, Func<byte[]>>? renditionProbes)
    {
        EnableKeyFrameRequests = true;
        H264ConfigurationProbe = h264Probe;
        RenditionConfigurationProbes = renditionProbes;
    }

    bool INegotiatedPublisher.TrySendAudio(StreamSample sample, CancellationToken cancellation) =>
        TrySendAudio(sample, cancellation);

    private volatile PublicationStatistics statistics = new();

    internal bool EnableKeyFrameRequests { get; set; }
    /// <summary>Offer selected tracks and allow a nonempty subset in the answer. Null requires both tracks.</summary>
    public WhipMediaTracks? RequestedTracks { get; init; }
    public WhipMediaTracks AcceptedTracks => acceptedTracks;
    private volatile WhipMediaTracks acceptedTracks;

    internal bool ConsumeKeyFrameRequest() => statistics.ConsumeKeyFrameRequest();
    bool INegotiatedPublisher.ConsumeKeyFrameRequest() => ConsumeKeyFrameRequest();

    public ConnectionStatistics GetStatistics(bool resetInterval = false) => statistics.Read(resetInterval);

    private sealed class PublicationStatistics
    {
        private readonly object statisticsGate = new();
        private volatile ReceiverEstimate? receiverEstimate;
        public volatile WebRtcPeer? Peer;
        public WhipMediaTracks Tracks { get; set; }
        public MediaTrafficCounter Media { get; } = new();
        public RembCallback OnRemb { get; }
        public Action OnPli { get; }
        private int keyFrameRequested;

        public PublicationStatistics()
        {
            OnRemb = (_, bitrate, _) => receiverEstimate = new ReceiverEstimate(bitrate, Stopwatch.GetTimestamp());
            OnPli = () => Interlocked.Exchange(ref keyFrameRequested, 1);
        }

        public bool ConsumeKeyFrameRequest() => Interlocked.Exchange(ref keyFrameRequested, 0) != 0;

        public ConnectionStatistics Read(bool resetInterval)
        {
            lock (statisticsGate)
            {
                var stats = Media.Read(resetInterval);
                stats = Peer?.AddRtpStatistics(stats, resetInterval, Tracks) ?? stats;
                var estimate = Tracks.HasFlag(WhipMediaTracks.Video) ? receiverEstimate : null;
                return estimate is null ? stats : stats with
                {
                    ReceiverEstimatedBitrate = estimate.Bitrate,
                    ReceiverEstimateAge = Stopwatch.GetElapsedTime(estimate.Timestamp)
                };
            }
        }

        private sealed record ReceiverEstimate(uint Bitrate, long Timestamp);
    }

    internal bool HasPendingSession => endpoint.HasSession;

    private readonly WebRtcEndpoint endpoint;
    private readonly string[] iceServers;
    private WebRtcPeer? peer;
    private int video = -1, audio = -1;
    internal Func<byte[]>? H264ConfigurationProbe { get; set; }
    internal IReadOnlyDictionary<byte, Func<byte[]>>? RenditionConfigurationProbes { get; set; }
    private int offeredProfile;
    private VideoStreamCodec videoCodec;
    private H264Parameters parameters = new();
    private WhipSimulcast? simulcast;
    private readonly Action<ReadOnlySpan<byte>> sendPacket;

    public WhipStreamSession(Uri url, string? bearerToken = null, IReadOnlyList<string>? iceServers = null)
    {
        if (!WebRtcEndpoint.IsHttp(url))
            throw new ArgumentException("An HTTP(S) WHIP endpoint is required.", nameof(url));
        sendPacket = packet => WebRtcPeer.SendPacket(video, packet);
        endpoint = new WebRtcEndpoint(url, bearerToken);
        this.iceServers = iceServers?.ToArray() ?? [];
    }

    /// <summary>Offer selected tracks and allow the peer to accept a nonempty subset.</summary>
    public WhipStreamSession(Uri url, WhipMediaTracks tracks, string? bearerToken = null,
        IReadOnlyList<string>? iceServers = null) : this(url, bearerToken, iceServers) => RequestedTracks = tracks;

    public static bool TryGetEndpoint(string url, out Uri? endpoint) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out endpoint) && WebRtcEndpoint.IsHttp(endpoint);

    public Task Completion => peer?.Completion ?? Task.CompletedTask;

    /// <summary>Returns Annex B SPS/PPS for an H.264 WHIP offer. Uses a disposable encoder so
    /// probing cannot advance the publisher's timestamps or consume its first keyframe.</summary>
    public static byte[] ReadH264Configuration(VideoEncoderSettings settings, VideoCodecRegistry registry,
        string? factoryIdentifier = null) => H264Configuration.Read(settings, registry, factoryIdentifier);

    public async Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        if (peer is not null || endpoint.HasSession)
            throw new InvalidOperationException("Close the previous WHIP session before publishing again.");
        format = format.SnapshotTracks();
        var offered = RequestedTracks ?? WhipMediaTracks.AudioVideo;
        if (offered is not (WhipMediaTracks.Audio or WhipMediaTracks.Video or WhipMediaTracks.AudioVideo))
            throw new ArgumentOutOfRangeException(nameof(RequestedTracks));
        bool offersVideo = offered.HasFlag(WhipMediaTracks.Video);
        bool offersAudio = offered.HasFlag(WhipMediaTracks.Audio);
        if (offersVideo && (format.Video.Codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9) ||
            format.Video.MaxBFrames != 0) ||
            offersAudio && format.Audio is not { Codec: AudioStreamCodec.Opus, SampleRate: 48000, Channels: 1 or 2 })
            throw new NotSupportedException("WHIP requires H.264 Annex B, VP8 or VP9 without B-frames and 48 kHz Opus.");
        videoCodec = format.Video.Codec;
        var publication = new PublicationStatistics();
        statistics = publication;
        parameters = new();
        if (offersVideo && videoCodec == VideoStreamCodec.H264AnnexB)
        {
            ReadParameters(format.Video.DecoderConfiguration);
            if (!parameters.Complete && H264ConfigurationProbe is { } probe)
            {
                cancellation.ThrowIfCancellationRequested();
                ReadParameters(probe());
                cancellation.ThrowIfCancellationRequested();
            }
        }
        string streamId = Guid.NewGuid().ToString("N");
        simulcast = format.IsMultitrack ? new WhipSimulcast(format, offered, streamId, parameters, RenditionConfigurationProbes, cancellation) : null;
        offeredProfile = simulcast?.Profile ?? parameters.Profile;
        string profile = offeredProfile.ToString("x6");
        try
        {
            peer = new WebRtcPeer(iceServers);
            video = offersVideo ? peer.AddTrack(video: true, send: true, streamId, profile, videoCodec, publication.OnRemb,
                onPli: EnableKeyFrameRequests ? publication.OnPli : null, simulcast: simulcast) : -1;
            audio = offersAudio ? peer.AddTrack(video: false, send: true, streamId, audioChannels: format.Audio.Channels) : -1;
            var accepted = offered;
            await peer.ConnectAsync(endpoint, sending: true, cancellation,
                validateVpAnswer: videoCodec == VideoStreamCodec.H264AnnexB ? null :
                    answer => VpSdp.ValidateAnswer(answer, videoCodec, format.Video),
                selectWhipTracks: RequestedTracks is null && simulcast is null ? null : SelectTracks).ConfigureAwait(false);
            acceptedTracks = accepted;
            publication.Tracks = accepted;
            publication.Peer = peer;

            IReadOnlyList<int> SelectTracks(string answer)
            {
                accepted = WebRtcSdp.ValidateWhipTracks(answer, offered, format.Video, profile, simulcast);
                if (simulcast is not null && (!accepted.HasFlag(WhipMediaTracks.Video) ||
                    RequestedTracks is null && accepted != offered))
                    throw new IOException("The WHIP endpoint rejected required media for simulcast.");
                var tracks = new List<int>(2);
                if (accepted.HasFlag(WhipMediaTracks.Video))
                    tracks.Add(video);
                if (accepted.HasFlag(WhipMediaTracks.Audio))
                    tracks.Add(audio);
                return tracks;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (peer is null || !acceptedTracks.HasFlag(WhipMediaTracks.Video))
            return Task.FromResult(false);

        if (simulcast is not null)
        {
            if (!rtcIsOpen(video)) return Task.FromResult(false);
            int bytes = simulcast.Send(sample, Timestamp(sample.PresentationTime, 90000), sendPacket);
            if (bytes > 0) statistics.Media.Add(true, bytes);
            return Task.FromResult(bytes > 0);
        }
        if (sample.TrackId != 0)
            throw new ArgumentException("Unknown WHIP video track.", nameof(sample));

        if (videoCodec != VideoStreamCodec.H264AnnexB)
        {
            // The VP9 frame marker and the two profile bits precede the flags.
            if (videoCodec == VideoStreamCodec.Vp9 && !sample.Data.IsEmpty && (sample.Data.Span[0] & 0xf0) != 0x80)
                throw new NotSupportedException("WHIP requires VP9 Profile 0 frames.");
            return Task.FromResult(Send(video, sample.Data.Span, Timestamp(sample.PresentationTime, 90000), isVideo: true));
        }

        bool idr = ReadParameters(sample.Data);
        // A driver may change profiles after a reconfiguration or differ from the probe.
        if (parameters.Sps.Length != 0 && (parameters.Sps.Length < 8 ||
            !WebRtcSdp.SupportsH264Profile(offeredProfile, parameters.Profile)))
            throw new NotSupportedException("The live H.264 stream is incompatible with the offered WHIP profile and level.");
        var sequence = parameters.Sps;
        var picture = parameters.Pps;
        if (idr && sequence.Length != 0 && picture.Length != 0)
        {
            // Put parameter sets before every IDR so a downstream viewer can join mid-stream.
            int length = checked(sequence.Length + picture.Length + sample.Data.Length);
            var data = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                sequence.CopyTo(data, 0);
                picture.CopyTo(data, sequence.Length);
                sample.Data.Span.CopyTo(data.AsSpan(sequence.Length + picture.Length));
                return Task.FromResult(Send(video, data.AsSpan(0, length), Timestamp(sample.PresentationTime, 90000), isVideo: true));
            }
            finally { ArrayPool<byte>.Shared.Return(data); }
        }
        return Task.FromResult(Send(video, sample.Data.Span, Timestamp(sample.PresentationTime, 90000), isVideo: true));
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        TrySendAudio(sample, cancellation);
        return Task.CompletedTask;
    }

    internal bool TrySendAudio(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (sample.TrackId != 0)
            throw new ArgumentException("Unknown WHIP audio track.", nameof(sample));
        return peer is not null && (acceptedTracks & WhipMediaTracks.Audio) != 0 &&
            Send(audio, sample.Data.Span, Timestamp(sample.PresentationTime, 48000), isVideo: false);
    }

    private bool ReadParameters(ReadOnlyMemory<byte> data) => parameters.Read(data);

    private static uint Timestamp(TimeSpan time, int clockRate) =>
        unchecked((uint)((Int128)time.Ticks * clockRate / TimeSpan.TicksPerSecond));

    private bool Send(int track, ReadOnlySpan<byte> sample, uint timestamp, bool isVideo)
    {
        var publication = statistics;
        if (!WebRtcPeer.Send(track, sample, timestamp))
            return false;
        publication.Media.Add(isVideo, sample.Length);
        return true;
    }

    public async Task CloseAsync(CancellationToken cancellation)
    {
        acceptedTracks = WhipMediaTracks.None;
        var publication = statistics;
        peer?.Dispose();
        publication.Peer = null;
        GC.KeepAlive(publication);
        peer = null;
        await endpoint.DeleteAsync(cancellation).ConfigureAwait(false);
    }

    public void Dispose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { CloseAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException) { }
    }
}
