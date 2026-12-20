using System.Diagnostics;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace RtmpMonitor;

// The transport and audio sink belong to one attempt. The UI samples only completed frames.
internal sealed class PlaybackReceiver(VideoCodecRegistry? videoCodecs = null) : IStreamPlaybackOutput
{
    private readonly AudioMonitor sound = new();
    private MediaDevice? activeSpeaker;
    private int peak;
    private readonly PublisherObserver observer = new();
    public volatile MediaDevice? Speaker;
    public bool Nvdec { get; init; }
    public long VideoFrames => observer.VideoFrames;
    public int TakePeak() => Interlocked.Exchange(ref peak, 0);
    public volatile ScreenFrame? Latest;
    public volatile ConnectionStatistics? Statistics;
    public volatile bool HasAudio, SoundAvailable, Muted, Connected;
    public volatile int BoundPort;
    public volatile int PublisherGeneration;
    internal Action<ScreenAudioFrame>? DecodedAudioObserver { get; init; }

    // Apply changes on the playback worker so switching cannot race disposal.
    private async Task UpdateSpeakerAsync(bool idle = false)
    {
        var requested = Muted || idle ? null : Speaker;
        if (activeSpeaker != requested)
        {
            SoundAvailable = false;
            activeSpeaker = requested;
            try { await sound.SetAsync(requested); }
            catch (Exception) { return; } // A missing speaker must not interrupt video.
        }
        SoundAvailable = sound.Enabled && sound.Error == null;
    }

    // The registry can fall back to a built-in decoder for an unsupported stream. Tag only
    // frames produced by NVDEC, including after a publisher or codec change.
    private sealed class NvdecDecoder : IVideoDecoderFactory
    {
        private readonly NvdecVideoDecoderFactory decoder = new();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ScreenFrame, object> frames = new();
        public string Identifier => decoder.Identifier;
        public IReadOnlyCollection<VideoStreamCodec> Codecs => decoder.Codecs;
        public bool IsAvailable(VideoStreamCodec codec) => decoder.IsAvailable(codec);
        public bool Contains(ScreenFrame frame) => frames.TryGetValue(frame, out _);
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
            decoder.Create(codec, (frame, time, duration) =>
            {
                frames.AddOrUpdate(frame, this);
                output(frame, time, duration);
            });
    }

    private NvdecDecoder? hardware;
    public bool IsHardwareFrame(ScreenFrame frame) => hardware?.Contains(frame) == true;

    private VideoCodecRegistry? CreateVideoCodecs()
    {
        if (!Nvdec) return null;
        var codecs = new VideoCodecRegistry();
        codecs.Register(hardware = new NvdecDecoder());
        return codecs;
    }

    // A second publisher can connect between polls without exposing the listening state.
    private sealed class PublisherObserver : IStreamPlaybackObserver
    {
        private int generation;
        private long videoFrames;
        public int Generation => Volatile.Read(ref generation);
        public long VideoFrames => Interlocked.Read(ref videoFrames);
        public void OnInputStreamStarted()
        {
            Interlocked.Exchange(ref videoFrames, 0);
            Interlocked.Increment(ref generation);
        }
        // Count every decoder output, including identical images and frames skipped by the playback clock.
        public void OnVideoFrame(TimeSpan presentationTime) => Interlocked.Increment(ref videoFrames);
        public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
    }

    public async Task RunAsync(string url, string? bearer, VideoStreamCodec codec, int localPort, CancellationToken token)
    {
        await using var lifetime = sound;
        token.ThrowIfCancellationRequested();
        bool local = localPort > 0;
        bool automatic = OperatingSystem.IsWindows() && !local && !Nvdec;
        var codecs = videoCodecs ?? CreateVideoCodecs();
        await using var session = local
            ? StreamSessionFactory.CreateRtmpListenerSession(localPort, codecs)
            : StreamSessionFactory.CreatePlaybackSession(url, bearer, codec, videoCodecs: codecs,
                waitForRtmpPlayStart: automatic);
        session.PlaybackObserver = observer;

        // The Windows speaker path uses automatic delivery. A local listener resets
        // its clock per publisher and NVDEC diagnostics need the original frame identity.
        if (automatic)
        {
            await UpdateSpeakerAsync();
            session.RegisterPlaybackOutput(this);
            session.SetAutomaticPlayback();
        }

        var connecting = session.ConnectAsync(token);
        // SRT may wait for a peer after binding. Report the actual endpoint so a
        // linked publisher cannot start if another process already owns the port.
        if (local || url.StartsWith("srt:", StringComparison.OrdinalIgnoreCase))
            BoundPort = (await session.WaitForLocalEndpointAsync())?.Port ?? 0;
        await connecting;
        if (automatic)
        {
            Connected = true;
            while (session.IsConnected)
            {
                Statistics = session.GetStatistics(resetInterval: true);
                await UpdateSpeakerAsync();
                await Task.Delay(500, token);
            }
        }
        else
            await PullAsync(session, local, token);

        token.ThrowIfCancellationRequested();
        await session.CloseAsync();
        if (session.GetLifecycleHistory().LastOrDefault()?.Error is { } error)
            throw new IOException("Playback interrupted.", error);
        if (!local && Latest == null && !HasAudio) throw new IOException("Stream ended before the first sample.");
    }

    public void OnVideo(ScreenFrame frame)
    {
        // Automatic playback can return the same borrowed frame on multiple audio ticks.
        var previous = Latest;
        if (previous != null && previous.Width == frame.Width && previous.Height == frame.Height &&
            previous.Format == frame.Format && previous.Pixels.Span.SequenceEqual(frame.Pixels.Span)) return;
        Latest = frame with { Pixels = frame.Pixels.ToArray(), Alpha = default };
    }

    // Keep audio indices contiguous even after a scheduling delay.
    private async Task PullAsync(StreamSession input, bool local, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        var clock = Stopwatch.StartNew();
        long tick = 0, nextReport = 0;
        var readAudio = input.GetAudio;
        var playAudio = OnAudio;
        while (input.IsConnected && await timer.WaitForNextTickAsync(token))
        {
            int generation = local ? observer.Generation : 0;
            var state = input.PlaybackState;
            bool listening = state == StreamPlaybackState.Listening;
            if (listening || generation != PublisherGeneration)
            {
                Connected = HasAudio = false;
                Latest = null;
                Interlocked.Exchange(ref peak, 0);
                Statistics = null;
                PublisherGeneration = generation;
                clock.Restart();
                tick = nextReport = 0;
                if (listening)
                {
                    if (activeSpeaker != null) await UpdateSpeakerAsync(idle: true);
                    continue;
                }
            }
            Connected = state is StreamPlaybackState.Connected or StreamPlaybackState.Buffering
                or StreamPlaybackState.Playing or StreamPlaybackState.Receiving;
            await UpdateSpeakerAsync();
            long due = clock.ElapsedMilliseconds / 20;
            tick = PullAudio(tick, due, readAudio, playAudio, token);
            if (input.GetVideo() is { } frame) Latest = frame;
            if (tick < nextReport) continue;
            nextReport = tick + 25;
            Statistics = input.GetStatistics(resetInterval: true);
        }
    }

    internal static long PullAudio(long tick, long due, Func<long, int, ScreenAudioFrame?> read,
        Action<long, ScreenAudioFrame> play, CancellationToken token)
    {
        // Consume every block to preserve the decoder clock. Retain up to 100 ms for the speaker.
        while (tick < due)
        {
            token.ThrowIfCancellationRequested();
            long sample = tick++ * 960;
            if (read(sample, 960) is { } pcm && due - tick < 5) play(sample, pcm);
        }
        return tick;
    }

    public void OnAudio(long firstSample, ScreenAudioFrame frame)
    {
        DecodedAudioObserver?.Invoke(frame);
        HasAudio = true;
        int level = 0;
        foreach (short sample in frame.Samples.Span) level = Math.Max(level, Math.Abs((int)sample));
        Volatile.Write(ref peak, level);
        if (SoundAvailable && !Muted) sound.Push(frame.Samples.ToArray());
    }
}
