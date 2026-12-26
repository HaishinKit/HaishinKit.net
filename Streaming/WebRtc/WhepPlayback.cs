using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using HaishinKit.Playback;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using static HaishinKit.Streaming.WebRtc.DataChannel;

namespace HaishinKit.Streaming.WebRtc;

/// <summary>Receives H.264, VP8 or VP9 with Opus from WHEP and exposes decoded NV12 and stereo PCM.</summary>
public sealed class WhepPlayback : IStreamPlayback, IBufferedPlayback, IConnectionStatisticsSource, IManagedPlaybackClock, IPendingSession
{
    bool IPendingSession.HasPendingSession => HasPendingSession;

    // Bound idle storage across all viewers to 4 MiB. Larger access units aren't retained.
    private static readonly ArrayPool<byte> FrameBuffers = ArrayPool<byte>.Create(256 * 1024, 8);
    private readonly object statisticsGate = new();
    public ConnectionStatistics GetStatistics(bool resetInterval = false)
    {
        lock (statisticsGate)
            return peer.AddRtpStatistics(queue.GetStatistics(resetInterval), resetInterval);
    }

    internal bool HasPendingSession => endpoint.HasSession;

    private readonly WebRtcEndpoint endpoint;
    private readonly WebRtcPeer peer;
    private readonly DecodedMediaPlayback playback = new(48000, 2, TimeProvider.System);
    private readonly FrameQueue queue = new(FrameBuffers, TimeProvider.System);
    private readonly FrameCallback onFrame;
    private readonly Task decoder;
    private readonly int videoTrack, audioTrack;
    private readonly VideoStreamCodec videoCodec;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim disposal = new(1, 1);
    private bool disposed;
    private bool pliNegotiated;

    private WhepPlayback(Uri url, string? token, IReadOnlyList<string> iceServers, VideoStreamCodec videoCodec,
        Func<IStreamPlaybackObserver?>? getObserver, VideoCodecRegistry? videoCodecs)
    {
        this.videoCodec = videoCodec;
        playback.GetObserver = getObserver;
        // A viewer can join well before the first decodable keyframe.
        playback.Clear();
        endpoint = new WebRtcEndpoint(url, token);
        peer = new WebRtcPeer(iceServers);
        onFrame = ReceiveFrame;
        try
        {
            videoTrack = peer.AddTrack(video: true, send: false, "", videoCodec: videoCodec);
            audioTrack = peer.AddTrack(video: false, send: false, "");
            Check(rtcSetFrameCallback(videoTrack, onFrame), "receive video frames");
            Check(rtcSetFrameCallback(audioTrack, onFrame), "receive Opus frames");
            decoder = Task.Run(() => Decode(getObserver is not null, videoCodecs));
            Completion = ObserveAsync();
        }
        catch
        {
            if (decoder is null) queue.CompleteAndDrain();
            peer.Dispose();
            stop.Dispose();
            throw;
        }
    }

    public static async Task<WhepPlayback> ConnectAsync(Uri url, string? bearerToken = null,
        IReadOnlyList<string>? iceServers = null, CancellationToken cancellation = default) =>
        await ConnectAsync(url, VideoStreamCodec.H264AnnexB, bearerToken, iceServers, cancellation).ConfigureAwait(false);

    public static Task<WhepPlayback> ConnectAsync(Uri url, VideoStreamCodec videoCodec, string? bearerToken = null,
        IReadOnlyList<string>? iceServers = null, CancellationToken cancellation = default) =>
        ConnectAsync(url, videoCodec, bearerToken, iceServers, cancellation, null);

    internal static async Task<WhepPlayback> ConnectAsync(Uri url, VideoStreamCodec videoCodec, string? bearerToken,
        IReadOnlyList<string>? iceServers, CancellationToken cancellation, Action<WhepPlayback>? transferOwnership,
        Func<IStreamPlaybackObserver?>? getObserver = null, VideoCodecRegistry? videoCodecs = null)
    {
        if (videoCodec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9))
            throw new ArgumentOutOfRangeException(nameof(videoCodec));
        if (!WebRtcEndpoint.IsHttp(url))
            throw new ArgumentException("An HTTP(S) WHEP endpoint is required.", nameof(url));
        var playback = new WhepPlayback(url, bearerToken, iceServers ?? [], videoCodec, getObserver, videoCodecs);
        transferOwnership?.Invoke(playback);
        try
        {
            await playback.peer.ConnectAsync(playback.endpoint, sending: false, cancellation, videoCodec == VideoStreamCodec.H264AnnexB ? null :
                answer => Volatile.Write(ref playback.pliNegotiated, VpSdp.ValidateAnswer(answer, videoCodec))).ConfigureAwait(false);
            return playback;
        }
        catch when (transferOwnership is null)
        {
            try { await playback.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (IsDeleteError(error)) { }
            throw;
        }
    }

    /// <summary>Establishes WHEP playback with an observer attached before any decoded media is received.</summary>
    public static Task<WhepPlayback> ConnectObservedAsync(Uri url, VideoStreamCodec videoCodec,
        IStreamPlaybackObserver observer, string? bearerToken = null, IReadOnlyList<string>? iceServers = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return ConnectAsync(url, videoCodec, bearerToken, iceServers, cancellation, transferOwnership: null, () => observer);
    }

    public ScreenFrame? GetVideo() => playback.ReadVideo();
    ScreenFrame? IBufferedPlayback.ReadVideo(PlaybackVideoReader reader) => playback.ReadVideo(reader);
    object? IBufferedPlayback.ReadVideoIdentity() => playback.ReadVideoIdentity();
    ScreenAudioFrame? IManagedPlaybackClock.GetManagedAudio(long firstSample, int samplesPerChannel) =>
        playback.ReadAudio(firstSample, samplesPerChannel, managedClock: true);

    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) => playback.ReadAudio(firstSample, samplesPerChannel);
    public Task Completion { get; }

    private async Task ObserveAsync()
    {
        Task finished = await Task.WhenAny(peer.Completion, decoder).ConfigureAwait(false);
        await finished.ConfigureAwait(false);
    }

    private void ReceiveFrame(int track, nint data, int size, in FrameInfo info, nint context)
    {
        if (size > 0)
            queue.Enqueue(track == videoTrack, data, size, info.Timestamp);
    }

    private void Decode(bool canObserve, VideoCodecRegistry? videoCodecs)
    {
        try { DecodeFrames(canObserve, videoCodecs); }
        // Close the writer even when creating a decoder fails. Only the decoder drains.
        finally { queue.CompleteAndDrain(); }
    }

    private void DecodeFrames(bool canObserve, VideoCodecRegistry? videoCodecs)
    {
        bool isH264 = videoCodec == VideoStreamCodec.H264AnnexB;
        bool isVp8 = videoCodec == VideoStreamCodec.Vp8;
        bool needsKeyframe = true;
        var avcRecovery = isH264 ? new AvcRecovery() : null;
        TimeSpan nextRequest = TimeSpan.Zero;
        using var video = VideoCodec.CreateDecoder(videoCodec, playback.QueueVideo, videoCodecs);
        using var opus = AudioCodec.CreateOpusPlaybackDecoder();
        var videoClock = new RtpClock(90000);
        var audioClock = new RtpClock(48000);
        bool synchronized = false;
        TimeSpan nextSyncCheck = TimeSpan.Zero;

        void DecodeFrame(Frame frame)
        {
            TimeSpan pts = (frame.Video ? videoClock : audioClock).Map(frame);
            if (!synchronized && videoClock.IsAnchored && audioClock.IsAnchored && frame.Arrival >= nextSyncCheck)
            {
                nextSyncCheck = frame.Arrival + TimeSpan.FromMilliseconds(250);
                if (TryReadSync(out uint videoRtp, out uint audioRtp, out TimeSpan ntpOffset))
                {
                    TimeSpan candidate = audioClock.Project(audioRtp) + ntpOffset - videoClock.Project(videoRtp);
                    if ((videoClock.Latest + candidate - audioClock.Latest).Duration() <= TimeSpan.FromMilliseconds(500))
                    {
                        synchronized = true;
                        if (candidate.Duration() >= TimeSpan.FromMilliseconds(20))
                            playback.ResynchronizeVideo(candidate);
                        Trace.TraceInformation("WHEP received valid RTCP sender reports.");
                    }
                }
            }

            if (!frame.Video)
            {
                ReadOnlySpan<short> observed = default;
                int channels = 0;
                var pcm = canObserve
                    ? opus.Decode(frame.Data, out observed, out channels)
                    : opus.DecodePlaybackOnly(frame.Data);
                if (pcm is not null)
                {
                    if (!observed.IsEmpty)
                        playback.ObserveDecoderAudio(pts, observed, opus.SampleRate, channels);
                    playback.AddAudio(pts, pcm);
                }
                RequestKeyframeIfNeeded(frame.Arrival);
                return;
            }

            ReadOnlySpan<byte> accessUnit = frame.Data;
            if (needsKeyframe && avcRecovery is not null)
                accessUnit = avcRecovery.Prepare(accessUnit, requireIdr: true);

            if (!accessUnit.IsEmpty && (isH264 || !needsKeyframe || IsVpKeyframe(accessUnit, isVp8)))
            {
                try
                {
                    playback.PushVideo(video, accessUnit, pts, null, stop.Token);
                    needsKeyframe = false;
                }
                catch (InvalidDataException) when (!isH264)
                {
                    needsKeyframe = true;
                }
            }

            RequestKeyframeIfNeeded(frame.Arrival);
        }

        void RequestKeyframeIfNeeded(TimeSpan arrival)
        {
            if (!needsKeyframe || !Volatile.Read(ref pliNegotiated) || arrival < nextRequest)
                return;

            _ = rtcRequestKeyframe(videoTrack);
            nextRequest = arrival + TimeSpan.FromSeconds(2);
        }

        try
        {
            // Media Foundation initialization, processing and disposal stay on the same MTA thread.
            queue.Consume(DecodeFrame, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private bool TryReadSync(out uint videoTimestamp, out uint audioTimestamp, out TimeSpan offset)
    {
        videoTimestamp = audioTimestamp = 0;
        offset = TimeSpan.Zero;
        if (rtcGetTrackRtcpSyncTimestamps(videoTrack, out ulong videoRtp, out ulong videoNtp) < 0 ||
            rtcGetTrackRtcpSyncTimestamps(audioTrack, out ulong audioRtp, out ulong audioNtp) < 0 ||
            videoNtp == 0 || audioNtp == 0)
            return false;

        // RTCP NTP is an unsigned 32.32 fixed-point timestamp. Use one nearby epoch
        // for both tracks to preserve the fractional precision and handle NTP rollover.
        double videoOffset = unchecked((long)(videoNtp - audioNtp)) / 4294967296.0;
        if (Math.Abs(videoOffset) > 10)
            return false;
        videoTimestamp = (uint)videoRtp;
        audioTimestamp = (uint)audioRtp;
        offset = TimeSpan.FromSeconds(videoOffset);
        return true;
    }

    private static bool IsVpKeyframe(ReadOnlySpan<byte> data, bool vp8) => vp8
        ? data.Length >= 10 && (data[0] & 1) == 0 && data[3] == 0x9d && data[4] == 0x01 && data[5] == 0x2a
        : data.Length >= 4 && (data[0] & 0xfc) == 0x80 && data[1] == 0x49 && data[2] == 0x83 && data[3] == 0x42;

    public async ValueTask DisposeAsync()
    {
        await disposal.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (!disposed)
                {
                    disposed = true;
                    playback.GetObserver = null;
                    stop.Cancel();
                    queue.Complete();
                    try { await decoder.ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or InvalidDataException or COMException or DllNotFoundException or
                        EntryPointNotFoundException or InvalidOperationException or BadImageFormatException or NotSupportedException) { }
                    finally
                    {
                        peer.Dispose();
                        stop.Dispose();
                    }
                }
            }
            finally
            {
                // Local shutdown is one-time. A later DisposeAsync can retry a failed DELETE.
                try { await DeleteSessionAsync().ConfigureAwait(false); }
                catch (Exception error) when (IsDeleteError(error))
                {
                    await DeleteSessionAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            disposal.Release();
            GC.KeepAlive(onFrame);
        }
    }

    private async Task DeleteSessionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await endpoint.DeleteAsync(timeout.Token).ConfigureAwait(false);
    }

    private static bool IsDeleteError(Exception error) =>
        error is IOException or HttpRequestException or OperationCanceledException;

    private readonly record struct Frame(bool Video, byte[] Buffer, int Length, uint Timestamp, TimeSpan Arrival)
    {
        public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);
    }

    private sealed class FrameQueue
    {
        private readonly MediaTrafficCounter media = new();
        private readonly ArrayPool<byte> pool;
        private readonly TimeProvider clock;
        private readonly long started;
        private readonly Channel<Frame> frames;
        private long drops;

        public FrameQueue(ArrayPool<byte> pool, TimeProvider clock)
        {
            this.pool = pool;
            this.clock = clock;
            started = clock.GetTimestamp();
            frames = Channel.CreateBounded<Frame>(new BoundedChannelOptions(96)
            {
                SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
            }, dropped =>
            {
                Interlocked.Increment(ref drops);
                this.pool.Return(dropped.Buffer);
            });
        }

        public ConnectionStatistics GetStatistics(bool reset) =>
            media.Read(reset) with { ReceiveQueueDrops = Interlocked.Read(ref drops) };

        public void Enqueue(bool video, nint data, int size, uint timestamp)
        {
            media.Add(video, size);
            if (size > 4 * 1024 * 1024 || frames.Reader.Completion.IsCompleted) return;

            byte[] buffer = pool.Rent(size);
            bool queued = false;
            try
            {
                // The native pointer expires when the callback returns.
                Marshal.Copy(data, buffer, 0, size);
                queued = frames.Writer.TryWrite(new Frame(video, buffer, size, timestamp, clock.GetElapsedTime(started)));
            }
            finally
            {
                if (!queued) pool.Return(buffer);
            }
        }

        public void Consume(Action<Frame> decode, CancellationToken cancellation)
        {
            while (frames.Reader.WaitToReadAsync(cancellation).AsTask().GetAwaiter().GetResult())
            {
                cancellation.ThrowIfCancellationRequested();
                if (!frames.Reader.TryRead(out var frame)) continue;
                try { decode(frame); }
                finally { pool.Return(frame.Buffer); }
            }
        }

        public void Complete() => frames.Writer.TryComplete();

        public void CompleteAndDrain()
        {
            Complete();
            while (frames.Reader.TryRead(out var frame))
                pool.Return(frame.Buffer);
        }
    }

    private sealed class RtpClock(int rate)
    {
        private TimeSpan? origin;
        private uint previous;
        private long elapsed;

        public bool IsAnchored => origin.HasValue;
        public TimeSpan Latest => Project(previous);

        public TimeSpan Project(uint timestamp) => origin.GetValueOrDefault() +
            TimeSpan.FromTicks((elapsed + unchecked((int)(timestamp - previous))) * TimeSpan.TicksPerSecond / rate);

        public TimeSpan Map(Frame frame)
        {
            if (origin is null)
            {
                origin = frame.Arrival;
                previous = frame.Timestamp;
            }
            elapsed += unchecked((int)(frame.Timestamp - previous));
            previous = frame.Timestamp;
            return origin.Value + TimeSpan.FromTicks(elapsed * TimeSpan.TicksPerSecond / rate);
        }
    }
}
