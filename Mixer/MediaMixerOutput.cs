using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Recording;
using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Streaming;
using HaishinKit.Streaming.WebRtc;

namespace HaishinKit.Mixer;

/// <summary>Encodes timed mixer callbacks and sends them through one owned publishing session.</summary>
/// <remarks>Start, render and dispose on the same worker thread (MTA on Windows). The mixer remains
/// caller-owned. Network backpressure is synchronous. Supply a shared timeline for both inputs.
/// Audio callback sizes may vary. Place timestamp discontinuities at encoder packet boundaries.</remarks>
public sealed partial class MediaMixerOutput : IMediaTrackOutput, IGpuVideoOutput, IDisposable
{
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly MediaMixer mixer;
    private readonly long attempt;
    private readonly CancellationToken cancellation;
    private readonly INegotiatedPublisher? negotiated;
    private readonly int bitrateCeiling;
    private int requestedBitrate;
    private long nextFeedback;
    private bool adaptVideoBitrate;

    private readonly EncodedPacketBuffer? videoPackets;
    private readonly IVideoEncoder? video;
    private volatile GpuVideoDiagnostic? lastGpuReadback;
    private readonly IAudioEncoder? audio;
    private readonly IStreamSession? recording;
    private readonly IAbortableRecording? stagedRecording;
    private readonly StreamSession? session;
    private readonly MediaTrafficCounter encoded = new();
    private readonly long? videoGeneration, audioGeneration;
    private readonly int audioBitrate;
    private int videoTargetBitrate;
    private readonly long videoDuration;
    private readonly TimeSpan videoOffset;
    private readonly MixerAudioFormat pcm;
    private readonly AudioInput? mainAudio;
    private readonly bool trimOpus;
    private readonly bool inferVideoDecodeTime;
    private bool failed, disposed;

    /// <summary>The output owns this session. Observe its lifecycle and statistics here.
    /// Dispose the output on the render thread to stop publishing.</summary>
    public StreamSession Session => session ??
        throw new InvalidOperationException("A local recorder has no network session.");

    /// <summary>Backend chosen by automatic GPU selection at startup. Null when
    /// using the standard encoder, a registration or an explicitly selected route.</summary>
    public string? SelectedVideoHardware => VideoEncoderSelection?.Backend;

    /// <summary>Automatic selection for the main video track, including rejected hardware candidates.
    /// Null if automatic selection was bypassed. Use <see cref="GetVideoTrackDiagnostics"/>
    /// for independent selections on additional tracks.</summary>
    public VideoCodecSelection? VideoEncoderSelection { get; }

    /// <summary>Why the last completed SubmitGpuVideo call requested packed input for the main video track.
    /// Null initially and after Accepted or Skipped. Safe to read from another thread.</summary>
    /// <remarks>Host deliveries, renditions and calls that throw leave the decision unchanged.
    /// A request does not indicate whether a readback succeeded. Use <see cref="GetVideoTrackDiagnostics"/>
    /// to inspect rendition scaling and readback decisions.</remarks>
    public GpuVideoDiagnostic? LastGpuReadbackDiagnostic => lastGpuReadback;

    /// <summary>Completion of this output's transport, including any connection failure.</summary>
    public Task TransportCompletion { get; }

    /// <summary>Publish to RTMP(S), SRT or HTTP(S) WHIP through the shared session factory.</summary>
    public static MediaMixerOutput StartPublishing(MediaMixer mixer, string destination,
        MediaMixerEncoding? encoding = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        encoding ??= new();
        StreamSessionRegistry.Default.ValidateEncoding(destination, encoding);
        return StartPublishing(mixer, format => StreamSessionFactory.CreatePublishingSession(destination, format),
            encoding, cancellation);
    }

    /// <summary>Wrap a custom transport or recording in a publishing session.
    /// The factory must return a new transport and runs on the session worker.</summary>
    public static MediaMixerOutput StartPublishing(MediaMixer mixer, Func<IStreamSession> createTransport,
        MediaMixerEncoding? encoding = null, CancellationToken cancellation = default,
        VideoCodecRegistry? videoRegistry = null, AudioCodecRegistry? audioRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(createTransport);
        return StartPublishing(mixer, format => new StreamSession(createTransport, format),
            encoding, cancellation, videoRegistry, audioRegistry);
    }

    /// <summary>Creates an owned publishing session with the encoders' actual stream format.
    /// Return a fresh, inactive session. The mixer remains caller-owned even on startup failure.</summary>
    public static MediaMixerOutput StartPublishing(MediaMixer mixer, Func<StreamPublishFormat, StreamSession> createSession,
        MediaMixerEncoding? encoding = null, CancellationToken cancellation = default,
        VideoCodecRegistry? videoRegistry = null, AudioCodecRegistry? audioRegistry = null) =>
        new(mixer, createSession, encoding ?? new(), cancellation, videoRegistry, audioRegistry);

    // File sinks, including the Windows MP4 writer, must open, write and finalize on this worker.
    internal static MediaMixerOutput StartRecording(MediaMixer mixer, Func<IStreamSession> createTransport,
        MediaMixerEncoding encoding, MediaRecordingTracks tracks, CancellationToken cancellation = default,
        VideoCodecRegistry? videoRegistry = null, AudioCodecRegistry? audioRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(createTransport);
        return new(mixer, null, encoding, cancellation, videoRegistry, audioRegistry, createTransport, tracks);
    }

    internal static void ValidateEncoding(MediaMixerEncoding settings, MediaRecordingTracks tracks)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Enum.IsDefined(tracks)) throw new ArgumentOutOfRangeException(nameof(tracks));
        bool offersVideo = tracks.HasFlag(MediaRecordingTracks.Video);
        bool offersAudio = tracks.HasFlag(MediaRecordingTracks.Audio);
        if (offersVideo)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.FrameRate);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(settings.FrameRate, TimeSpan.TicksPerSecond);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.VideoBitrate);
            if (!Enum.IsDefined(settings.VideoCodec))
                throw new NotSupportedException("Expected H.264, HEVC, AV1, VP8 or VP9.");
            if (settings.VideoCodec != VideoStreamCodec.H264AnnexB &&
                (settings.H264Profile != null || settings.H264Level != null))
                throw new ArgumentException("An AVC profile or level requires H.264.", nameof(settings));
            if (settings.GopSize == 0)
                throw new ArgumentException("Invalid keyframe interval.", nameof(settings));
        }
        if (offersAudio)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.AudioBitrate);
            if (!Enum.IsDefined(settings.AudioCodec))
                throw new ArgumentException("Invalid audio codec.", nameof(settings));
        }
    }

    private MediaMixerOutput(MediaMixer mixer, Func<StreamPublishFormat, StreamSession>? createSession,
        MediaMixerEncoding settings, CancellationToken cancellation, VideoCodecRegistry? videoRegistry, AudioCodecRegistry? audioRegistry,
        Func<IStreamSession>? createRecording = null, MediaRecordingTracks tracks = MediaRecordingTracks.AudioVideo)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        if (createRecording == null) ArgumentNullException.ThrowIfNull(createSession);
        ValidateEncoding(settings, tracks);
        bool offersVideo = tracks.HasFlag(MediaRecordingTracks.Video);
        bool offersAudio = tracks.HasFlag(MediaRecordingTracks.Audio);
        if (OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
            throw new InvalidOperationException("Start the output on an MTA worker thread.");
        cancellation.ThrowIfCancellationRequested();

        this.mixer = mixer;
        this.cancellation = cancellation;
        pcm = mixer.AudioFormat ?? new MixerAudioFormat(48_000, 2);
        ArgumentNullException.ThrowIfNull(settings.VideoRenditions);
        ArgumentNullException.ThrowIfNull(settings.AudioChannelTracks);
        ArgumentNullException.ThrowIfNull(settings.VideoInputs);
        ArgumentNullException.ThrowIfNull(settings.AudioMixTracks);
        if (!Enum.IsDefined(settings.TrackFailurePolicy)) throw new ArgumentException("Unknown track failure policy.");
        long videos = (long)settings.VideoRenditions.Count + settings.VideoInputs.Count;
        long sounds = (long)settings.AudioChannelTracks.Count + settings.AudioMixTracks.Count;
        if (videos > byte.MaxValue || sounds > byte.MaxValue)
            throw new ArgumentException("At most 255 additional tracks of each kind can be published.", nameof(settings));
        if (videos != 0 || sounds != 0)
        {
            if (createRecording != null || settings.MaxBFrames != 0)
                throw new NotSupportedException("Additional mixer tracks require a live publication without B-frames.");
            if (videos != 0 && videoRegistry?.IsHlgOutput == true)
                throw new NotSupportedException("Mixer video renditions require SDR.");
            extra = new AdditionalTracks(settings.TrackFailurePolicy == AdditionalTrackFailurePolicy.DisableFailedTrack);
        }
        Func<byte[]>? h264Probe = null;
        byte[]? liveHeader = null;
        if (offersVideo)
        {
            videoDuration = TimeSpan.TicksPerSecond / settings.FrameRate;
            var registry = videoRegistry ?? VideoCodecRegistry.Shared;
            video = OpenEncoder(settings, mixer.Width, mixer.Height, settings.VideoBitrate, registry,
                createRecording == null, out var selection, out h264Probe, out liveHeader);
            VideoEncoderSelection = selection;
            registry.AutomaticHlgOutput?.SetPublishingBackend(SelectedVideoHardware);
        }
        try
        {
            AudioStreamFormat format = new(settings.AudioCodec, pcm.SampleRate, pcm.Channels, default);
            if (offersAudio)
            {
                audio = AudioCodec.CreateEncoder(settings.AudioCodec,
                    new(pcm.SampleRate, pcm.Channels, settings.AudioBitrate), audioRegistry);
                if (audio.Lookahead < 0 || audio.SamplesPerFrame <= 0 ||
                    (settings.AudioCodec == AudioStreamCodec.Opus &&
                     (pcm.SampleRate != 48_000 || audio.SamplesPerFrame is not (120 or 240 or 480 or 960 or 1920 or 2880))))
                    throw new NotSupportedException("The audio encoder has an invalid packet size, sample rate or lookahead.");
                format = audio.GetStreamFormat();
                if (format.Codec != settings.AudioCodec || format.SampleRate != pcm.SampleRate ||
                    format.Channels != pcm.Channels || format.DecoderConfiguration.IsEmpty)
                    throw new NotSupportedException("The audio encoder does not match the requested PCM and packet format.");

                // AAC has no pre-skip field. Shift both video clocks by the encoder delay.
                if (settings.AudioCodec == AudioStreamCodec.AacRaw)
                    videoOffset = TimeSpan.FromTicks((long)audio.Lookahead * TimeSpan.TicksPerSecond / pcm.SampleRate);
                mainAudio = new(0, audio, -1, new short[checked(audio.SamplesPerFrame * pcm.Channels)],
                    pcm.Channels, audio.Lookahead);
                audioBitrate = settings.AudioBitrate;
                audioGeneration = EncoderGeneration.Next();
            }
            if (video != null)
            {
                videoGeneration = EncoderGeneration.Next();
                bitrateCeiling = requestedBitrate = settings.VideoBitrate;
                videoTargetBitrate = (video as VideoCodec)?.EncoderTargetBitrate ?? settings.VideoBitrate;
            }
            var publication = new StreamPublishFormat(new(settings.VideoCodec,
                mixer.Width, mixer.Height, settings.FrameRate, (SelectedVideoHardware == null ? video?.ReadSequenceHeader() : liveHeader) ?? [])
                { MaxBFrames = offersVideo ? settings.MaxBFrames : 0 }, format)
            {
                VideoBitrate = bitrateCeiling,
                AudioBitrate = audioBitrate
            };
            if (extra != null)
                publication = OpenTracks(publication, settings, videoRegistry ?? VideoCodecRegistry.Shared, audioRegistry);
            IStreamSession transport;
            if (createRecording != null)
            {
                recording = createRecording() ?? throw new InvalidOperationException("No recorder was supplied.");
                transport = recording;
                stagedRecording = recording as IAbortableRecording;
                recording.PublishAsync(publication, cancellation).GetAwaiter().GetResult();
                TransportCompletion = recording.Completion;
                trimOpus = settings.AudioCodec == AudioStreamCodec.Opus && recording is TransportStreamRecording;
            }
            else
            {
                var candidate = createSession!(publication) ?? throw new InvalidOperationException("No publishing session was supplied.");
                if (candidate.Mode != StreamSessionMode.Publish || candidate.ReadyState != StreamSessionReadyState.Closed)
                    throw new InvalidOperationException("Return a fresh, inactive publishing session.");
                session = candidate;
                var connection = session.ConnectPublisher(cancellation,
                    publisher => ConfigurePublisher(publisher, publication.Video, h264Probe));
                TransportCompletion = connection.Completion;
                attempt = connection.Number;
                meters = connection.Meters;
                meters[true, 0].Target = videoTargetBitrate;
                if (extra != null)
                    foreach (var layer in extra.Videos)
                        if (layer.Encoder is VideoCodec { EncoderTargetBitrate: int applied })
                            meters[true, layer.Id].Target = applied;
                transport = connection.Transport;
                // Encoders can emit negative composition offsets that RTMP readers discard.
                inferVideoDecodeTime = settings.MaxBFrames > 0 &&
                    transport is IMixerPublisher { ReordersVideo: true };
                // Custom publication factories may also return an SDK recording sink.
                stagedRecording = transport as IAbortableRecording;
                trimOpus = settings.AudioCodec == AudioStreamCodec.Opus &&
                    transport is IMixerPublisher { SupportsOpusTrim: true } or TransportStreamRecording;
                negotiated = transport as INegotiatedPublisher;
                if ((negotiated is null || negotiated.AcceptedTracks.HasFlag(WhipMediaTracks.Video)) &&
                    video is VideoCodec { EncoderTargetBitrate: int initialTarget })
                    session.ReportVideoTargetBitrate(initialTarget);
                adaptVideoBitrate = settings.AdaptVideoBitrate;
            }
            // Only these sealed SDK destinations consume the bytes before returning,
            // or copy deferred data (reorder window and early fragmented MP4 audio).
            // Custom destinations retain the independent public results.
            if (transport is IMixerPublisher
                or Mp4Recording or FragmentedMp4Recording or TransportStreamRecording
#if WINDOWS
                or MediaFoundationMp4Recording
#endif
                )
            {
                borrowAudio = true;
                if (video is VideoCodec { BufferedEncoder: not null } or VideoCodec { BufferedGpuEncoder: not null } ||
                    extra?.Videos.Count > 0) videoPackets = new();
            }
            mixer.RegisterOutput(this);
        }
        catch
        {
            using (video)
            using (audio)
            using (extra)
            using (recording)
            {
                stagedRecording?.Abort();
                session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            throw;
        }
    }

    private void ConfigurePublisher(IStreamSession publisher, VideoStreamFormat video, Func<byte[]>? h264Probe)
    {
        if (publisher is not IMixerPublisher output) return;
        if (output.ReordersVideo)
            EncodedMediaTimingBuffer.ValidateMixerTiming(video);
        output.ConfigureMixer(h264Probe, extra?.H264Probes);
    }

    public ConnectionStatistics? GetConnectionStatistics(bool resetInterval = false) =>
        disposed ? null : session?.GetStatistics(resetInterval);

    /// <summary>Samples this output's encoder counters, including local files and final drained samples.</summary>
    public MixerEncodingStatistics GetEncodingStatistics(bool resetInterval = false)
    {
        var sample = encoded.Read(resetInterval);
        return new(bitrateCeiling, audioBitrate, sample.Total, sample.Interval, sample.IntervalDuration)
        {
            AudioGeneration = audioGeneration,
            VideoGeneration = videoGeneration,
            EncoderVideoTargetBitrate = video == null ? null : Volatile.Read(ref videoTargetBitrate)
        };
    }

    /// <summary>Samples the mixer, encoders and transport on the owning render thread.</summary>
    public MixerOutputStatistics GetStatistics(ManagedMediaMixer? capture = null, bool resetInterval = false)
    {
        CheckThread();
        if (capture != null && !ReferenceEquals(capture.Mixer, mixer))
            throw new ArgumentException("The capture tracks must feed this encoder's mixer.", nameof(capture));
        return new(capture?.GetCaptureStatistics(resetInterval) ?? [],
            GetEncodingStatistics(resetInterval), GetConnectionStatistics(resetInterval));
    }

    public void RequestKeyFrame()
    {
        CheckActive();
        RequestKeyFrames(feedback: false);
    }

    private void RequestKeyFrames(bool feedback)
    {
        // A PLI can refer to any rendition. A backend that cannot force an IDR
        // must not prevent other encoders from recovering. Manual errors propagate.
        static void Request(IVideoEncoder encoder, bool feedback)
        {
            try { encoder.RequestKeyFrame(); }
            catch (Exception error) when (feedback &&
                error is NotSupportedException or COMException or EntryPointNotFoundException) { }
        }

        if (video != null) Request(video, feedback);
        if (extra != null)
            foreach (var layer in extra.Videos)
            {
                if (meters![true, layer.Id].Failure != null) continue;
                try { Request(layer.Encoder, feedback); }
                catch (Exception error) when (feedback && Disable(error, true, layer.Id, droppedInput: false)) { }
            }
    }

    public int SetTargetBitrate(int bitrate)
    {
        CheckActive();
        if (video == null) throw new NotSupportedException("No video track.");
        var applied = video.SetTargetBitrate(bitrate);
        Volatile.Write(ref videoTargetBitrate, applied);
        if (meters != null) meters[true, 0].Target = applied;
        requestedBitrate = bitrate;
        session?.ReportVideoTargetBitrate(applied);
        return applied;
    }

    private void ApplyFeedback(INegotiatedPublisher publisher)
    {
        if (publisher.ConsumeKeyFrameRequest()) RequestKeyFrames(feedback: true);
        if (!adaptVideoBitrate || Environment.TickCount64 < nextFeedback) return;
        nextFeedback = Environment.TickCount64 + (long)ReceiverBitrateEstimate.DefaultInterval.TotalMilliseconds;
        ApplyReceiverEstimate(publisher.GetStatistics());
    }

    private void ApplyReceiverEstimate(ConnectionStatistics statistics)
    {
        if (ReceiverBitrateEstimate.SelectTarget(statistics, bitrateCeiling,
            ReceiverBitrateEstimate.DefaultEstimateAge) is not int target || target == requestedBitrate)
            return;

        // A backend may reject an individual estimate. Keep the last accepted target
        // and try the next fresh estimate. Manual changes still surface errors.
        try { SetTargetBitrate(target); }
        catch (EntryPointNotFoundException) { adaptVideoBitrate = false; }
        catch (Exception error) when (error is COMException or NotSupportedException or
            ArgumentOutOfRangeException or IOException or InvalidOperationException and not ObjectDisposedException) { }
    }

    /// <summary>Offers a borrowed GPU image to the primary encoder on the output thread.</summary>
    /// <returns>Only Readback requests packed input. See LastGpuReadbackDiagnostic for the reason.</returns>
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan presentationTime, GpuVideoFrame surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (disposed || video == null || session is { IsConnected: false } || TransportCompletion.IsCompleted ||
            (negotiated != null && (negotiated.AcceptedTracks & WhipMediaTracks.Video) == 0))
            return Complete(GpuVideoSubmission.Skipped);
        CheckActive();
        if (surface.Width != mixer.Width || surface.Height != mixer.Height)
            return Complete(GpuVideoSubmission.Readback, GpuVideoReadback.SizeMismatch);
        if (video is not IGpuVideoEncoder gpu || !gpu.CanEncode(surface))
            return Complete(GpuVideoSubmission.Readback, GpuVideoReadback.EncoderFallback(video));
        return Complete(EncodeVideo(presentationTime, default, surface) ? GpuVideoSubmission.Accepted : GpuVideoSubmission.Skipped);

        GpuVideoSubmission Complete(GpuVideoSubmission result, GpuVideoDiagnostic? diagnostic = null)
        {
            lastGpuReadback = diagnostic;
            return result;
        }
    }

    void IMediaMixerOutput.OnVideo(TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height) =>
        EncodeVideo(presentationTime, nv12, null);

    private bool EncodeVideo(TimeSpan presentationTime, ReadOnlySpan<byte> nv12, GpuVideoFrame? surface)
    {
        if (disposed || video == null || session is { IsConnected: false } || TransportCompletion.IsCompleted) return false;
        CheckActive();
        try
        {
            if (negotiated is not null)
            {
                if ((negotiated.AcceptedTracks & WhipMediaTracks.Video) == 0) return false;
                ApplyFeedback(negotiated);
            }
            EncodePicture(0, video, nv12, surface, presentationTime.Ticks);
            if (extra?.Videos.Count > 0) EncodeRenditions(nv12, surface, presentationTime.Ticks);
            return true;
        }
        catch { failed = true; throw; }
    }

    private void SendVideo(IReadOnlyList<EncodedSample> samples, CancellationToken token, byte trackId = 0)
    {
        foreach (var packet in samples)
        {
            var sample = new StreamSample(packet.Data, TimeSpan.FromTicks(packet.Timestamp) + videoOffset,
                !inferVideoDecodeTime && packet.DecodeTimestamp is long dts ? TimeSpan.FromTicks(dts) + videoOffset : null)
            {
                TrackId = trackId,
                IsKeyFrame = packet.IsKeyFrame == true
            };
            SendSample(sample, true, token);
        }
    }

    void IFormattedMediaMixerOutput.OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (disposed || audio == null || samples.IsEmpty || session is { IsConnected: false } || TransportCompletion.IsCompleted) return;
        if (negotiated is not null && (negotiated.AcceptedTracks & WhipMediaTracks.Audio) == 0) return;
        CheckActive();
        if (format != pcm || samples.Length % pcm.Channels != 0)
            throw new ArgumentException("The PCM block must match the mixer audio format.", nameof(samples));

        FeedAudio(mainAudio!, presentationTime, samples);
    }

    private readonly bool borrowAudio;

    private void FeedAudio(AudioInput input, TimeSpan presentationTime, ReadOnlySpan<short> samples)
    {
        try
        {
            if (input.HasAudio && input.Buffered == 0 && input.Lookahead > 0)
                FlushBeforeGap(input, presentationTime);
            input.HasAudio = true;
            if (input.Buffered == 0)
            {
                input.Origin = presentationTime;
                input.PacketSample = 0;
            }
            while (!samples.IsEmpty)
            {
                int length = Math.Min(samples.Length, input.Frame.Length - input.Buffered);
                samples[..length].CopyTo(input.Frame.AsSpan(input.Buffered));
                samples = samples[length..];
                input.Buffered += length;
                if (input.Buffered == input.Frame.Length) SendAudio(input, cancellation);
            }
        }
        catch { failed = true; throw; }
    }

    private void FlushBeforeGap(AudioInput input, TimeSpan presentationTime)
    {
        // Delayed samples still belong to the previous timeline.
        Int128 ticks = (Int128)presentationTime.Ticks - input.Origin.Ticks;
        Int128 gap = (ticks * pcm.SampleRate + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond - input.PacketSample;
        if (gap <= 0) return;

        Array.Clear(input.Frame);
        int size = input.SamplesPerFrame;
        for (long sent = 0; sent < input.Lookahead; sent += size)
        {
            if (gap < size)
            {
                input.Buffered = (int)gap * input.Channels;
                break;
            }
            SendAudio(input, cancellation);
            gap -= size;
        }
    }

    private void SendAudio(AudioInput input, CancellationToken token, int endTrim = 0)
    {
        token.ThrowIfCancellationRequested();
        long start = input.PacketSample - (trimOpus ? input.Lookahead : 0);
        var time = input.Origin + TimeSpan.FromTicks((long)((Int128)start * TimeSpan.TicksPerSecond / pcm.SampleRate));
        int trim = trimOpus ? endTrim : 0;
        EncodeAudio(input, time, trim, token);
        if (input.Id == 0 && extra != null)
        {
            foreach (var track in extra.Audio)
            {
                if (track.Channel < 0) continue;
                for (int i = 0; i < track.Frame.Length; i++)
                    track.Frame[i] = input.Frame[i * pcm.Channels + track.Channel];
                EncodeAudio(track, time, trim, token);
            }
        }
        input.PacketSample += input.SamplesPerFrame;
        input.Buffered = 0;
    }

    private void EncodeAudio(AudioInput input, TimeSpan time, int trim, CancellationToken token)
    {
        var meter = meters?[false, input.Id];
        if (meter?.Failure != null) { meter.Drop(); return; }
        var borrowed = borrowAudio ? (input.Encoder as AudioCodec)?.BufferedEncoder : null;
        ReadOnlyMemory<byte> payload;
        long begin = System.Diagnostics.Stopwatch.GetTimestamp();
        try { payload = borrowed?.EncodeBorrowed(input.Frame) ?? input.Encoder.Encode(input.Frame); }
        catch (Exception error) when (Disable(error, false, input.Id)) { return; }
        meter?.Encoded(begin);
        SendSample(new StreamSample(payload, time) { TrackId = input.Id, EndTrimSamples = trim }, false, token);
    }

    private void DrainAudio(AudioInput input, CancellationToken token)
    {
        if (!input.HasAudio || meters?[false, input.Id].Failure != null) return;
        long remaining = (long)input.Buffered / input.Channels + input.Lookahead;
        while (remaining > 0)
        {
            input.Frame.AsSpan(input.Buffered).Clear();
            remaining -= input.SamplesPerFrame;
            SendAudio(input, token, (int)Math.Max(0, -remaining));
        }
    }

    private void SendSample(StreamSample sample, bool isVideo, CancellationToken token)
    {
        encoded.Add(isVideo, sample.Data.Length);
        if (recording == null)
            Session.SendAsync(sample, isVideo, token, attempt).GetAwaiter().GetResult();
        else if (isVideo)
            recording.SendVideoAsync(sample, token).GetAwaiter().GetResult();
        else
            recording.SendAudioAsync(sample, token).GetAwaiter().GetResult();
    }

    private void CheckActive()
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (failed) throw new InvalidOperationException("The mixer output has failed.");
        cancellation.ThrowIfCancellationRequested();
    }

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("Use the worker thread that created the mixer output.");
    }

    /// <summary>Detaches from the mixer, flushes pending media on a clean stop, and closes the session.</summary>
    public void Dispose()
    {
        CheckThread();
        if (disposed) return;
        disposed = true;
        mixer.UnregisterOutput(this);
        using (video)
        using (audio)
        using (extra)
        using (recording)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            bool drained = false;
            try
            {
                if (failed || cancellation.IsCancellationRequested ||
                    TransportCompletion.IsCompleted || session is { IsConnected: false })
                    return;
                if (video != null && (negotiated is null || negotiated.AcceptedTracks.HasFlag(WhipMediaTracks.Video)))
                {
                    SendVideo(video.Drain(), timeout.Token);
                    if (extra != null)
                        foreach (var layer in extra.Videos)
                        {
                            if (meters![true, layer.Id].Failure != null) continue;
                            IReadOnlyList<EncodedSample> packets;
                            try { packets = layer.Encoder.Drain(); }
                            catch (Exception error) when (Disable(error, true, layer.Id, droppedInput: false)) { continue; }
                            SendVideo(packets, timeout.Token, layer.Id);
                        }
                }
                if (mainAudio != null) DrainAudio(mainAudio, timeout.Token);
                if (extra != null)
                    foreach (var bus in extra.Audio)
                        if (bus.Channel < 0) DrainAudio(bus, timeout.Token);
                drained = true;
            }
            finally
            {
                if (!drained || cancellation.IsCancellationRequested || timeout.IsCancellationRequested)
                    stagedRecording?.Abort();
                if (recording == null)
                    Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                else
                    recording.CloseAsync(timeout.Token).GetAwaiter().GetResult();
            }
        }
    }
}
