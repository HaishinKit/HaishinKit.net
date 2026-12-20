using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using HaishinKit.Codecs;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Publishes Annex B H.264 or Enhanced RTMP HEVC, VP8, VP9 or AV1 with AAC-LC or Opus over RTMP or RTMPS.</summary>
public sealed class RtmpStreamSession : IStreamSession, IConnectionStatisticsSource, IMixerPublisher, IMeteredVideoPublisher
{
    Task<bool> IMeteredVideoPublisher.SendVideoCoreAsync(StreamSample sample, CancellationToken cancellation, TrackMeter? timedMeter) =>
        SendVideoCoreAsync(sample, cancellation, timedMeter);

    bool IMixerPublisher.ReordersVideo => true;

    void IMixerPublisher.ConfigureMixer(bool useEncoderDecodeTime, Func<byte[]>? h264Probe,
        IReadOnlyDictionary<byte, Func<byte[]>>? renditionProbes) => DeriveAv1Configuration = true;

    private readonly IRtmpPublication publisher;
    private readonly PacketBuffer videoBuffer = new();
    private readonly PacketBuffer audioBuffer = new();

    // A send may suspend while the socket drains. Only completed sends can lend
    // their buffer to the next call, even if the caller submitted overlapping writes.
    private sealed class PacketBuffer
    {
        private MemoryStream? available;

        public Lease Rent() => new(this, Interlocked.Exchange(ref available, null) ?? new MemoryStream());

        public readonly struct Lease(PacketBuffer owner, MemoryStream stream) : IDisposable
        {
            public MemoryStream Stream => stream;
            public ReadOnlyMemory<byte> Data => stream.GetBuffer().AsMemory(0, checked((int)stream.Length));

            public void Dispose()
            {
                stream.SetLength(0);
                Interlocked.CompareExchange(ref owner.available, stream, null);
            }
        }
    }

    public RtmpStreamSession(string destination) : this(new RtmpPublisher(destination)) { }

    internal RtmpStreamSession(IRtmpPublication publisher) => this.publisher = publisher;

    /// <summary>Optional source color information sent before the first video sequence header.</summary>
    /// <remarks>Requires an Enhanced RTMP peer that accepts video metadata. Does not convert pixels.</remarks>
    public RtmpColorInfo? ColorInfo { get; init; }
    public ConnectionStatistics GetStatistics(bool resetInterval = false) => publisher.GetStatistics(resetInterval);
    private readonly CancellationTokenSource shutdown = new();
    private sealed class VideoTrack
    {
        public AvcRtmpPacketizer? Avc;
        public HevcRtmpPacketizer? Hevc;
        public byte[]? FourCc;
        public bool AwaitingVp8Configuration;
        public bool AwaitingAv1KeyFrame;
        public bool AwaitingAv1Configuration;
        public uint? LastTimestamp;
    }

    private VideoTrack video = new();
    private Dictionary<byte, VideoTrack>? additionalVideo;
    private Dictionary<byte, AudioStreamCodec>? additionalAudio;
    private bool multitrack;
    internal bool DeriveAv1Configuration { get; set; }
    private bool opus;
    private bool enhancedAvc;
    private bool enhancedAac;
    private bool nanoseconds;
    private bool started;
    private volatile bool closed;

    private readonly SemaphoreSlim timingGate = new(1);
    private EncodedMediaTimingBuffer? timing;
    private TaskCompletionSource? timingInitialized;
    private TaskCompletionSource? timingFailed;
    private MemoryStream? videoPrefix;
    private Task? receiveControls;
    private volatile bool timingStartupExpired;
    private bool sentTimedVideo;

    public Task Completion { get; private set; } = Task.CompletedTask;

    private static void ValidateAudio(AudioStreamFormat audio)
    {
        if (audio.Codec is not (AudioStreamCodec.AacRaw or AudioStreamCodec.Opus) || audio.DecoderConfiguration.IsEmpty)
            throw new NotSupportedException("RTMP requires configured raw AAC or Opus.");
        if (audio.Codec == AudioStreamCodec.Opus)
        {
            ReadOnlySpan<byte> head = audio.DecoderConfiguration.Span;
            if (audio.SampleRate is not (8000 or 12000 or 16000 or 24000 or 48000) ||
                audio.Channels is not (1 or 2) ||
                head.Length < 19 || !head.StartsWith("OpusHead"u8) ||
                head[8] is < 1 or > 15 || head[9] != audio.Channels || head[18] != 0)
                throw new ArgumentException("RTMP Opus requires a matching mono or stereo OpusHead with mapping family zero.", nameof(audio));
        }
    }

    private VideoTrack CreateVideoTrack(VideoStreamFormat format)
    {
        var track = new VideoTrack();
        bool vp8 = format.Codec == VideoStreamCodec.Vp8;
        bool vp9 = format.Codec == VideoStreamCodec.Vp9;
        bool av1 = format.Codec == VideoStreamCodec.Av1;
        if (!Enum.IsDefined(format.Codec) || (vp9 && format.DecoderConfiguration.IsEmpty))
            throw new NotSupportedException("RTMP requires H.264 or HEVC Annex B, VP8, configured VP9 or AV1.");
        track.AwaitingAv1Configuration = av1 && DeriveAv1Configuration && format.DecoderConfiguration.IsEmpty;
        if (av1 && !track.AwaitingAv1Configuration &&
            (format.DecoderConfiguration.Length < 4 || format.DecoderConfiguration.Span[0] != 0x81))
            throw new ArgumentException("AV1 publishing requires the payload of a version 1 AV1CodecConfigurationRecord.", nameof(format));
        if (format.Codec == VideoStreamCodec.HevcAnnexB)
            track.Hevc = new HevcRtmpPacketizer(format.DecoderConfiguration);
        else if (format.Codec == VideoStreamCodec.H264AnnexB)
            track.Avc = new AvcRtmpPacketizer(format.DecoderConfiguration.ToArray()) { RefreshConfiguration = true };
        else
            track.FourCc = System.Text.Encoding.ASCII.GetBytes(RtmpVideoMetadata.FourCc(format.Codec));
        track.AwaitingVp8Configuration = vp8;
        track.AwaitingAv1KeyFrame = av1;
        return track;
    }

    public async Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        if (started || closed)
            throw new InvalidOperationException("Create a new RTMP session for each publication.");
        format = format.SnapshotTracks();
        multitrack = format.IsMultitrack;
        if (multitrack && (format.Video.MaxBFrames != 0 || format.AdditionalVideoTracks.Any(t => t.Format.MaxBFrames != 0)))
            throw new NotSupportedException("Multitrack RTMP requires MaxBFrames = 0 on every video track.");
        ValidateAudio(format.Audio);
        opus = format.Audio.Codec == AudioStreamCodec.Opus;
        video = CreateVideoTrack(format.Video);
        if (multitrack)
        {
            additionalVideo = format.AdditionalVideoTracks.ToDictionary(t => t.TrackId, t => CreateVideoTrack(t.Format));
            foreach (var track in format.AdditionalAudioTracks)
                ValidateAudio(track.Format);
            additionalAudio = format.AdditionalAudioTracks.ToDictionary(t => t.TrackId, t => t.Format.Codec);
        }
        ArgumentOutOfRangeException.ThrowIfNegative(format.Video.MaxBFrames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(format.Video.MaxBFrames, 16);
        if (format.Video.MaxBFrames > 0)
        {
            if (format.Video.Codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB))
                throw new NotSupportedException("RTMP B-frame timing requires AVC or HEVC.");
            timing = new(format.Video.MaxBFrames, format.Video.FrameRate, allowAudioPreroll: true, acceptDecodeTime: true);
            timingInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
            timingFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        byte[]? color = ColorInfo == null ? null : RtmpVideoMetadata.Encode(format.Video.Codec, ColorInfo);
        await publisher.ConnectAsync(format, cancellation).ConfigureAwait(false);
        var capabilities = publisher.ServerCapabilities;
        nanoseconds = capabilities.SupportsNanosecondTimestamps;
        enhancedAvc = multitrack || video.Avc != null && capabilities.UseEnhancedAvc;
        enhancedAac = multitrack || !opus && capabilities.UseEnhancedAac;
        receiveControls = publisher.ReceiveControlsAsync(shutdown.Token);
        Completion = receiveControls;
        started = true;
        if (multitrack)
            await publisher.SendMediaAsync(18, 0, RtmpMultitrack.Metadata(format), cancellation).ConfigureAwait(false);
        else if (video.AwaitingVp8Configuration || opus)
        {
            var metadata = new Dictionary<string, object?>
            {
                ["width"] = (double)format.Video.Width,
                ["height"] = (double)format.Video.Height,
                ["framerate"] = (double)format.Video.FrameRate,
                ["videocodecid"] = enhancedAvc ? (double)BinaryPrimitives.ReadUInt32BigEndian("avc1"u8)
                    : video.Hevc is not null ? (double)BinaryPrimitives.ReadUInt32BigEndian("hvc1"u8)
                    : video.FourCc is { } enhanced ? (double)BinaryPrimitives.ReadUInt32BigEndian(enhanced) : 7d,
                ["audiocodecid"] = opus ? (double)BinaryPrimitives.ReadUInt32BigEndian("Opus"u8)
                    : enhancedAac ? (double)BinaryPrimitives.ReadUInt32BigEndian("mp4a"u8) : 10d,
                ["audiosamplerate"] = (double)format.Audio.SampleRate,
                ["stereo"] = format.Audio.Channels == 2
            };
            await publisher.SendMediaAsync(18, 0, RtmpAmf0.Encode("@setDataFrame", "onMetaData", new RtmpAmf0.EcmaArray(metadata)), cancellation)
                .ConfigureAwait(false);
        }
        if (color != null)
            await SendVideoHeaderAsync(color, 0, 0, cancellation).ConfigureAwait(false);
        await SendAudioHeaderAsync(format.Audio, 0, cancellation).ConfigureAwait(false);
        foreach (var t in format.AdditionalAudioTracks)
            await SendAudioHeaderAsync(t.Format, t.TrackId, cancellation).ConfigureAwait(false);
        await SendInitialVideoAsync(format.Video, video, 0, cancellation).ConfigureAwait(false);
        foreach (var t in format.AdditionalVideoTracks)
            await SendInitialVideoAsync(t.Format, additionalVideo![t.TrackId], t.TrackId, cancellation).ConfigureAwait(false);
        if (timingInitialized is not null)
            Completion = ObserveTimingAsync(receiveControls, timingInitialized.Task);
    }

    private Task SendAudioHeaderAsync(AudioStreamFormat audio, byte id, CancellationToken cancellation)
    {
        byte[] config = audio.Codec == AudioStreamCodec.Opus
            ? [0x90, .. "Opus"u8, .. audio.DecoderConfiguration.Span]
            : enhancedAac ? [0x90, .. "mp4a"u8, .. audio.DecoderConfiguration.Span]
            : [0xaf, 0, .. audio.DecoderConfiguration.Span];
        return publisher.SendMediaAsync(8, 0, RtmpMultitrack.Wrap(config, RtmpMultitrack.Audio, id, multitrack), cancellation);
    }

    private Task SendInitialVideoAsync(VideoStreamFormat format, VideoTrack track, byte id, CancellationToken cancellation) =>
        track.FourCc != null && !track.AwaitingVp8Configuration && !track.AwaitingAv1Configuration
            ? SendVideoHeaderAsync([0x90, .. track.FourCc, .. format.DecoderConfiguration.Span], 0, id, cancellation)
            : Task.CompletedTask;

    private Task SendVideoHeaderAsync(byte[] tag, uint stamp, byte id, CancellationToken cancellation) =>
        publisher.SendMediaAsync(9, stamp, RtmpMultitrack.Wrap(tag, RtmpMultitrack.Video, id, multitrack), cancellation);

    private async Task ObserveTimingAsync(Task controls, Task initialized)
    {
        Task startup = initialized.WaitAsync(timing!.QueueWindow, shutdown.Token);
        Task failure = timingFailed!.Task;
        if (await Task.WhenAny(controls, startup, failure).ConfigureAwait(false) == startup)
        {
            try { await startup.ConfigureAwait(false); }
            catch (OperationCanceledException) when (failure.IsCompleted)
            {
                await failure.ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                timingStartupExpired = true;
                DiscardTimingIfIdle();
                await shutdown.CancelAsync().ConfigureAwait(false);
                throw new InvalidDataException("Encoded media timing did not initialize within the reorder window.", exception);
            }
        }
        Task completed = await Task.WhenAny(controls, failure).ConfigureAwait(false);
        if (controls.IsCompleted)
            DiscardTimingIfIdle();
        await (failure.IsCompleted ? failure : completed).ConfigureAwait(false);
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation) =>
        SendVideoCoreAsync(sample, cancellation, null);

    internal async Task<bool> SendVideoCoreAsync(StreamSample sample, CancellationToken cancellation, TrackMeter? timedMeter)
    {
        EnsurePublishing();
        if (sample.TrackId != 0 && (!multitrack || !additionalVideo!.ContainsKey(sample.TrackId)))
            throw new ArgumentException("Undeclared RTMP video track.", nameof(sample));
        if (timing is not null)
            return await SendTimedAsync(sample, video: true, cancellation, timedMeter).ConfigureAwait(false);
        return await WriteVideoAsync(sample, cancellation).ConfigureAwait(false);
    }

    private async Task<bool> WriteVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        var track = sample.TrackId == 0 ? video : additionalVideo![sample.TrackId];
        var hevc = track.Hevc;
        var avc = track.Avc;
        if (hevc is not null || avc is not null)
        {
            TimeSpan decodeTime = sample.DecodeTime ?? sample.PresentationTime;
            long offset = sample.PresentationTime.Ticks / TimeSpan.TicksPerMillisecond -
                decodeTime.Ticks / TimeSpan.TicksPerMillisecond;
            if (offset is < -0x800000 or > 0x7fffff)
                throw new InvalidDataException("Composition offset cannot be represented in RTMP.");
            if (hevc is not null || (sample.DecodeTime is { } explicitTime && explicitTime != sample.PresentationTime))
                ArgumentOutOfRangeException.ThrowIfLessThan(decodeTime, TimeSpan.Zero);
            uint timestamp = timing is not null ? CheckedTimestamp(decodeTime) : Timestamp(decodeTime);
            using var packet = videoBuffer.Rent();
            int nanos = RtmpModEx.Reserve(packet.Stream, sample, nanoseconds && (hevc != null || enhancedAvc));
            int start = RtmpMultitrack.Reserve(packet.Stream, multitrack);
            byte[]? configuration = hevc is not null
                ? hevc.WriteFrame(sample.Data, (int)offset, packet.Stream)
                : avc!.WriteFrame(sample.Data, (int)offset, packet.Stream, enhancedAvc);
            var frame = packet.Data;
            bool initialAvc = avc is not null && timing is null && track.LastTimestamp is null;
            if (!frame.IsEmpty)
            {
                if (timing is not null && timestamp <= track.LastTimestamp)
                    throw new InvalidDataException("Video decode timestamps must increase at millisecond resolution.");
                track.LastTimestamp = timestamp;
            }
            if (configuration is not null)
                await SendVideoHeaderAsync(configuration, initialAvc ? 0 : timestamp, sample.TrackId, cancellation)
                    .ConfigureAwait(false);
            if (frame.IsEmpty)
                return false;
            RtmpMultitrack.Finish(packet.Stream, start, RtmpMultitrack.Video, sample.TrackId);
            RtmpModEx.Finish(packet.Stream, nanos);
            await publisher.SendMediaAsync(9, timestamp, frame, cancellation).ConfigureAwait(false);
            return true;
        }
        if (sample.DecodeTime is { } dts && dts != sample.PresentationTime)
            throw new NotSupportedException("This RTMP session expects video in presentation order.");
        if (track.FourCc is { } enhancedFourCc)
        {
            if (sample.Data.IsEmpty || (track.AwaitingAv1KeyFrame && !sample.IsKeyFrame))
                return false;
            if (track.AwaitingAv1Configuration)
            {
                byte[] sequence = [0x90, .. enhancedFourCc, .. Av1Configuration.FromKeyFrame(sample.Data.Span)];
                await SendVideoHeaderAsync(sequence, Timestamp(sample.PresentationTime), sample.TrackId, cancellation).ConfigureAwait(false);
                track.AwaitingAv1Configuration = false;
            }
            if (track.AwaitingVp8Configuration)
            {
                if (!sample.IsKeyFrame)
                    return false;
                byte[] sequence = [0x90, .. enhancedFourCc, .. Vp8Configuration(sample.Data.Span)];
                await SendVideoHeaderAsync(sequence, Timestamp(sample.PresentationTime), sample.TrackId, cancellation).ConfigureAwait(false);
                track.AwaitingVp8Configuration = false;
            }
            using var packet = videoBuffer.Rent();
            int nanos = RtmpModEx.Reserve(packet.Stream, sample, nanoseconds);
            int start = RtmpMultitrack.Reserve(packet.Stream, multitrack);
            packet.Stream.WriteByte(sample.IsKeyFrame ? (byte)0x91 : (byte)0xa1);
            packet.Stream.Write(enhancedFourCc);
            packet.Stream.Write(sample.Data.Span);
            RtmpMultitrack.Finish(packet.Stream, start, RtmpMultitrack.Video, sample.TrackId);
            RtmpModEx.Finish(packet.Stream, nanos);
            await publisher.SendMediaAsync(9, Timestamp(sample.PresentationTime), packet.Data, cancellation).ConfigureAwait(false);
            track.AwaitingAv1KeyFrame = false;
            return true;
        }
        throw new InvalidOperationException("The RTMP video packetizer is unavailable.");
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        EnsurePublishing();
        if (sample.TrackId != 0 && (!multitrack || !additionalAudio!.ContainsKey(sample.TrackId)))
            throw new ArgumentException("Undeclared RTMP audio track.", nameof(sample));
        return timing is null ? WriteAudioAsync(sample, cancellation) : SendTimedAsync(sample, video: false, cancellation);
    }

    private async Task WriteAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        uint timestamp = timing is null ? Timestamp(sample.PresentationTime) : CheckedTimestamp(sample.PresentationTime);
        using var packet = audioBuffer.Rent();
        bool isOpus = sample.TrackId == 0 ? opus : additionalAudio![sample.TrackId] == AudioStreamCodec.Opus;
        int nanos = RtmpModEx.Reserve(packet.Stream, sample, nanoseconds && (isOpus || enhancedAac));
        int start = RtmpMultitrack.Reserve(packet.Stream, multitrack);
        if (isOpus || enhancedAac)
        {
            packet.Stream.WriteByte(0x91);
            packet.Stream.Write(isOpus ? "Opus"u8 : "mp4a"u8);
        }
        else
            packet.Stream.Write([0xaf, 1]);
        packet.Stream.Write(sample.Data.Span);
        RtmpMultitrack.Finish(packet.Stream, start, RtmpMultitrack.Audio, sample.TrackId);
        RtmpModEx.Finish(packet.Stream, nanos);
        await publisher.SendMediaAsync(8, timestamp, packet.Data, cancellation).ConfigureAwait(false);
    }

    private async Task<bool> SendTimedAsync(StreamSample sample, bool video, CancellationToken cancellation, TrackMeter? timedMeter = null)
    {
        await timingGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            EnsurePublishing();
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (sample.Data.Length > EncodedMediaTimingBuffer.ByteCapacity - timing!.PendingBytes -
                    (videoPrefix?.Length ?? 0))
                    throw new InvalidDataException("Encoded media exceeded the timing buffer capacity.");
                if (video && !PrepareTimedVideo(sample))
                    return sentTimedVideo;
                // The timing gate owns both the prefix and the borrowed output through the last write.
                var prefix = video ? videoPrefix : null;
                var samples = timing.Append(sample, video, prefix == null ? default :
                    prefix.GetBuffer().AsSpan(0, checked((int)prefix.Length)));
                prefix?.SetLength(0);
                if (timing.IsInitialized)
                    timingInitialized!.TrySetResult();
                await WriteTimedAsync(samples, cancellation).ConfigureAwait(false);
                // The queue has accepted this picture even during lookahead. Standalone
                // parameter sets returned above are not pictures.
                timedMeter?.Sent(sample.Data.Length);
                return sentTimedVideo;
            }
            catch (Exception exception)
            {
                DiscardTiming();
                timingFailed!.TrySetException(exception);
                await shutdown.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            timingGate.Release();
            if (shutdown.IsCancellationRequested || timingStartupExpired || receiveControls?.IsCompleted == true)
                DiscardTimingIfIdle();
        }
    }

    private async Task WriteTimedAsync(List<EncodedMediaTimingBuffer.TimedSample> samples, CancellationToken cancellation)
    {
        foreach (var item in samples)
        {
            if (item.Video)
                sentTimedVideo |= await WriteVideoAsync(item.Sample, cancellation).ConfigureAwait(false);
            else
                await WriteAudioAsync(item.Sample, cancellation).ConfigureAwait(false);
        }
    }

    private bool PrepareTimedVideo(StreamSample sample)
    {
        bool picture = false;
        bool parameters = false;
        foreach (var unit in AnnexB.Enumerate(sample.Data))
        {
            if (video.Hevc is not null)
            {
                if (unit.Length < 2)
                    throw new InvalidDataException("Invalid HEVC NAL header.");
                int type = (unit.Span[0] >> 1) & 63;
                picture |= type <= 31;
                parameters |= type is >= 32 and <= 34;
            }
            else
            {
                int type = unit.Span[0] & 31;
                picture |= type is 1 or 5;
                parameters |= type is 7 or 8;
            }
        }
        // Bind standalone parameters to the next picture so their order survives timing lookahead.
        if (!picture)
        {
            if (parameters)
                (videoPrefix ??= new MemoryStream()).Write(sample.Data.Span);
            return false;
        }
        return true;
    }

    private void DiscardTiming()
    {
        timing!.Discard();
        videoPrefix?.Dispose();
        videoPrefix = null;
    }

    private void DiscardTimingIfIdle()
    {
        if (timing is null || !timingGate.Wait(0))
            return;
        try { DiscardTiming(); }
        finally { timingGate.Release(); }
    }

    public async Task CloseAsync(CancellationToken cancellation)
    {
        if (closed)
            return;
        closed = true;
        try
        {
            if (timing is not null)
            {
                await timingGate.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    if (started && !timingStartupExpired && timingFailed?.Task.IsCompleted == false &&
                        receiveControls is { IsCompleted: false })
                    {
                        // Emit the final reorder window and the audio waiting for it before closing the stream.
                        var remaining = timing.Complete();
                        timingInitialized!.TrySetResult();
                        await WriteTimedAsync(remaining, cancellation).ConfigureAwait(false);
                    }
                }
                finally
                {
                    DiscardTiming();
                    timingGate.Release();
                }
            }
            if (started)
                await publisher.CloseStreamAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            await shutdown.CancelAsync().ConfigureAwait(false);
            try { await (receiveControls ?? Task.CompletedTask).ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException) { }
        }
    }

    private void EnsurePublishing()
    {
        if (timingFailed?.Task.IsCompleted == true)
            timingFailed.Task.GetAwaiter().GetResult();
        if (timingStartupExpired)
            throw new InvalidDataException("Encoded media timing did not initialize within the reorder window.");
        if (!started || closed)
            throw new InvalidOperationException("The RTMP session is not publishing.");
        if (timing is not null && receiveControls is { IsCompleted: true } controls)
        {
            controls.GetAwaiter().GetResult();
            throw new RtmpChunks.StreamClosedException();
        }
    }

    private static byte[] Vp8Configuration(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 10 || (frame[0] & 1) != 0 || !frame[3..6].SequenceEqual(new byte[] { 0x9d, 0x01, 0x2a }))
            throw new InvalidDataException("Invalid VP8 keyframe.");
        return [(byte)((frame[0] >> 1) & 7), 0, 0x82, 2, 2, 6, 0, 0];
    }

    private static uint Timestamp(TimeSpan time) =>
        unchecked((uint)(Math.Max(0, time.Ticks) / TimeSpan.TicksPerMillisecond));

    private static uint CheckedTimestamp(TimeSpan time)
    {
        long milliseconds = time.Ticks / TimeSpan.TicksPerMillisecond;
        if (time < TimeSpan.Zero || milliseconds > uint.MaxValue)
            throw new InvalidDataException("Decode timestamp cannot be represented in RTMP.");
        return (uint)milliseconds;
    }

    public void Dispose()
    {
        closed = true;
        DiscardTimingIfIdle();
        shutdown.Cancel();
        publisher.Dispose();
        shutdown.Dispose();
    }
}
