using System.Runtime.InteropServices;
#if WINDOWS
using VulkanAv1Decoder = HaishinKit.Codecs.VulkanVideo.VulkanAv1Decoder;
using HaishinKit.Interop.MediaFoundation;
#endif
using HaishinKit.Codecs;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HaishinKit.Playback;
using HaishinKit.Mixer.Screens;

namespace HaishinKit.Streaming.Rtmp;

public enum RtmpInputState { Stopped, Connecting, Listening, Connected, Buffering, Playing, Failed }

/// <summary>Plays an RTMP stream or accepts one local publisher, using the platform's playback decoders.</summary>
public sealed class RtmpInput : IStreamPlayback, IBufferedPlayback, IConnectionStatisticsSource, IManagedPlaybackClock, IPlaybackStatus, IPlaybackPolicy, IPlaybackPreparation
{
    StreamPlaybackState IPlaybackStatus.PlaybackState => State switch
    {
        RtmpInputState.Listening => StreamPlaybackState.Listening,
        RtmpInputState.Connecting => StreamPlaybackState.Connecting,
        RtmpInputState.Connected => StreamPlaybackState.Connected,
        RtmpInputState.Buffering => StreamPlaybackState.Buffering,
        RtmpInputState.Playing => StreamPlaybackState.Playing,
        RtmpInputState.Failed => StreamPlaybackState.Failed,
        _ => StreamPlaybackState.Ended
    };

    PlaybackCatchUpPolicy IPlaybackPolicy.CatchUpPolicy => PlaybackCatchUpPolicy.RepeatedPausedVideo;

    async Task IPlaybackPreparation.PrepareAsync(CancellationToken cancellation)
    {
        if (OperatingSystem.IsLinux() && UseVulkanAv1Decoder)
        {
            await PrepareVulkanAv1Async(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
        }
        if (HlgPlayback) await PrepareHlgDecoderAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>Video track to decode. Zero selects the default, including untagged video.</summary>
    public byte VideoTrackId { get; init; }

    /// <summary>Audio track to decode. Zero selects the default, including untagged audio.</summary>
    public byte AudioTrackId { get; init; }

    /// <summary>Optionally observes decoder and playback output. Set to null to detach.</summary>
    /// <remarks>The registration is retained when this input is stopped and reused.</remarks>
    public IStreamPlaybackObserver? PlaybackObserver
    {
        get => playback.Observer;
        set => playback.Observer = value;
    }

    internal Func<IStreamPlaybackObserver?>? GetPlaybackObserver
    {
        set => playback.GetObserver = value;
    }

    private readonly DecodedMediaPlayback playback = new(48000, 2, TimeProvider.System);
    private readonly RtmpMediaEvents mediaEvents = new();

    /// <summary>Latest color information on the active input, or null before metadata or after reset.</summary>
    public RtmpColorInfo? ReceivedColorInfo => mediaEvents.ColorInfo;

    /// <summary>Receives video color changes and resets on the decoder worker before the next picture.</summary>
    public event EventHandler<RtmpColorInfoEventArgs>? ColorInfoChanged
    {
        add => mediaEvents.ColorInfoChanged += value;
        remove => mediaEvents.ColorInfoChanged -= value;
    }

    /// <summary>Reports the exact timestamp for each ModEx timestamp on the decoder worker.</summary>
    public event EventHandler<RtmpTimestampEventArgs>? TimestampReceived
    {
        add => mediaEvents.TimestampReceived += value;
        remove => mediaEvents.TimestampReceived -= value;
    }
    private readonly VideoCodecRegistry videoCodecs;
    private CancellationTokenSource? stop;
    private Task? worker;
    private volatile RtmpInputState state;
    private volatile InputStatistics? statistics;
    private readonly MediaTrafficCounter emptyStatistics = new();

    public ConnectionStatistics GetStatistics(bool resetInterval = false)
    {
        var current = statistics;
        return current is null ? emptyStatistics.Read(resetInterval) :
            current.GetStatistics(resetInterval);
    }

    private sealed record InputStatistics(RtmpTransportTraffic Transport)
    {
        public MediaTrafficCounter Media { get; } = new();
        public ConnectionStatistics GetStatistics(bool resetInterval) =>
            Transport.Started ? Media.Read(resetInterval, Transport.BytesSent, Transport.BytesReceived) :
                Media.Read(resetInterval);
    }
    public RtmpInputState State => state == RtmpInputState.Connected && playback.HasDecodedMedia
        ? playback.IsBuffering ? RtmpInputState.Buffering : RtmpInputState.Playing : state;
    public bool IsRunning => worker is { IsCompleted: false };

    /// <summary>Request P010 output for a limited-range BT.2020 HLG HEVC or AV1 stream.</summary>
    /// <remarks>
    /// Automatic playback tries native Main10 hardware first, then the host decoder on startup failure.
    /// An explicit HLG or Vulkan AV1 selection requires that backend.
    /// Enhanced RTMP SequenceEnd drains the HEVC decoder while the RTMP connection stays active.
    /// A stream stop or connection close ends live playback immediately and clears queued frames.
    /// </remarks>
    public bool HlgPlayback { get; init; }

    /// <summary>Use the optional Vulkan Video backend for Enhanced RTMP AV1.</summary>
    public bool UseVulkanAv1Decoder { get; init; }

    private readonly Lazy<bool> vulkanAv1Available = new(Codecs.VulkanVideo.VulkanAv1Decoder.IsSupported);
    private static readonly object sessionProbeGate = new();
    private static Task<bool>? pendingVulkanProbe;
    private bool sessionVulkanVerified;
    private (bool Hevc, bool Av1)? sessionHlg;

    internal async Task PrepareHlgDecoderAsync(CancellationToken cancellation)
    {
        if (videoCodecs.HlgDecoder is { } selected)
        {
            foreach (var codec in selected.Codecs)
            {
                cancellation.ThrowIfCancellationRequested();
                ValidateHlgSelection(codec);
                var probe = selected is CodecCapabilities.HlgSelection builtin
                    ? builtin.ProbeForSession() : Task.Run(() => selected.IsAvailable(codec), cancellation);
                if (!await probe.WaitAsync(cancellation).ConfigureAwait(false))
                    throw new NotSupportedException($"The selected {codec} HLG decoder is unavailable.");
            }
        }
        if (UseVulkanAv1Decoder && !sessionVulkanVerified)
            await PrepareVulkanAv1Async(cancellation).ConfigureAwait(false);

        // Resolve automatic routes before network I/O too. A native probe may outlive
        // cancellation, but it must never start a listener or send a connect request.
        bool hevc = videoCodecs.HlgFactory(VideoStreamCodec.HevcAnnexB) != null ||
            await videoCodecs.HasAutomaticHlgAsync(VideoStreamCodec.HevcAnnexB, cancellation).ConfigureAwait(false);
        bool av1 = UseVulkanAv1Decoder || videoCodecs.HlgFactory(VideoStreamCodec.Av1) != null ||
            await videoCodecs.HasAutomaticHlgAsync(VideoStreamCodec.Av1, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (!hevc && !av1) throw new NotSupportedException("No supported HLG video decoder is available.");
        sessionHlg = (hevc, av1);
    }

    private void ValidateHlgSelection(VideoStreamCodec codec)
    {
        if (UseVulkanAv1Decoder && codec == VideoStreamCodec.Av1)
            throw new ArgumentException("Select only one explicit HLG AV1 decoder.");
        if (codec is not (VideoStreamCodec.Av1 or VideoStreamCodec.HevcAnnexB))
            throw new NotSupportedException($"Unsupported HLG codec: {codec}.");
    }

    // A driver call cannot be canceled. Only the probe can outlive startup, never
    // network I/O. Concurrent starts and retries share an unfinished probe.
    internal async Task PrepareVulkanAv1Async(CancellationToken cancellation)
    {
        Task<bool> probe;
        lock (sessionProbeGate)
        {
            if (pendingVulkanProbe is not { IsCompleted: false })
                pendingVulkanProbe = Task.Run(Codecs.VulkanVideo.VulkanAv1Decoder.IsSupported);
            probe = pendingVulkanProbe;
        }
        if (!await probe.WaitAsync(cancellation).ConfigureAwait(false))
            throw new NotSupportedException("Vulkan Video AV1 decoding is unavailable.");
        sessionVulkanVerified = true;
    }

    /// <summary>Probes Vulkan AV1 before starting network I/O. The result is cached for this input.</summary>
    /// <remarks>May block while loading the driver. Run on a worker thread when called from a UI.</remarks>
    public bool ProbeVulkanAv1Decoder() => sessionVulkanVerified || vulkanAv1Available.Value;

    /// <summary>Checks the selected AV1 HLG backend without starting playback. Call on a worker thread.</summary>
    /// <remarks>The driver must also support the stream's 10-bit profile and dimensions.</remarks>
    public bool ProbeHlgAv1Decoder() => UseVulkanAv1Decoder ? ProbeVulkanAv1Decoder() :
        videoCodecs.HasHlgDecoder(VideoStreamCodec.Av1);

    /// <summary>Checks the HEVC Main10 HLG decoder on this platform. Call on an MTA worker thread.</summary>
    public bool ProbeHlgHevcDecoder() => videoCodecs.HasHlgDecoder(VideoStreamCodec.HevcAnnexB);

    public RtmpInput() : this(VideoCodecRegistry.Shared) { }

    public RtmpInput(bool hlgPlayback = false, bool useVulkanAv1Decoder = false) : this()
    {
        HlgPlayback = hlgPlayback;
        UseVulkanAv1Decoder = useVulkanAv1Decoder;
    }

    /// <summary>Uses the specified registry for SDR and HLG video playback on this input.</summary>
    public RtmpInput(VideoCodecRegistry videoCodecs)
    {
        ArgumentNullException.ThrowIfNull(videoCodecs);
        this.videoCodecs = videoCodecs;
    }

    public void Play(string url) => Play(url, null);

    internal Task PlaybackWorker => worker!;
    internal Exception? PlaybackError { get; private set; }

    internal void Play(string url, TaskCompletionSource? ready, CancellationToken startup = default,
        bool waitForPlayStart = true)
    {
        RtmpPublisher.ParsePlaybackUrl(url);
        Start(RtmpInputState.Connecting, async token =>
        {
            using var player = new RtmpPublisher(url);
            var counters = new InputStatistics(player.StatisticsTransport);
            statistics = counters;
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(TimeSpan.FromSeconds(10));
            await player.PlayAsync(connect.Token, PlaybackFourCc(), HlgPlayback).ConfigureAwait(false);
            if (ready is null || !waitForPlayStart)
            {
                state = RtmpInputState.Connected;
                ready?.TrySetResult();
            }
            ReadMedia(player.ReadMessageAsync, player.IsMediaStream, token, counters.Media,
                ready: ready, startup: connect.Token);
        }, ready, startup);
    }

    /// <summary>Listen on a fixed loopback port. Use CreateRtmpListenerSession for an ephemeral port.</summary>
    public void Listen(int port) => Listen(port, null, default);

    internal void Listen(int port, Action<IPEndPoint>? bound, CancellationToken startup)
    {
        if (bound is null || port != 0) ArgumentOutOfRangeException.ThrowIfLessThan(port, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        Start(RtmpInputState.Connecting, async token =>
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            try
            {
                state = RtmpInputState.Listening;
                bound?.Invoke((IPEndPoint)listener.LocalEndpoint);
                while (!token.IsCancellationRequested)
                {
                    using var peer = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    peer.NoDelay = true;
                    try
                    {
                        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
                        pending.CancelAfter(TimeSpan.FromSeconds(10));
                        NetworkStream transport = peer.GetStream();
                        await AcceptHandshake(transport, pending.Token).ConfigureAwait(false);
                        var counters = new InputStatistics(new RtmpTransportTraffic());
                        var chunks = new RtmpChunks(transport, counters.Transport);
                        statistics = counters;
                        await AcceptPublish(chunks, pending.Token).ConfigureAwait(false);
                        playback.NotifyInputStarted();
                        state = RtmpInputState.Connected;
                        ReadMedia(chunks.ReadAsync, id => id == 1, token, counters.Media, chunks);
                    }
                    catch (Exception error) when (IsInputError(error)) { }
                    finally
                    {
                        mediaEvents.ColorInfo = null;
                        playback.Clear();
                        statistics = null;
                        state = RtmpInputState.Listening;
                    }
                }
            }
            finally { listener.Stop(); }
        }, startup: startup);
    }

    private void Start(RtmpInputState initial, Func<CancellationToken, Task> receive,
        TaskCompletionSource? ready = null, CancellationToken startup = default)
    {
        if (stop is not null)
            throw new InvalidOperationException("Stop the previous RTMP input first.");
#if !WINDOWS
        if (!OperatingSystem.IsLinux() && (!OperatingSystem.IsMacOS() || UseVulkanAv1Decoder))
            throw new PlatformNotSupportedException("Portable RTMP playback requires Linux or macOS. Vulkan Video requires Linux.");
#endif
        if (UseVulkanAv1Decoder && (OperatingSystem.IsLinux() || HlgPlayback) && !ProbeVulkanAv1Decoder())
            throw new NotSupportedException("Vulkan Video AV1 decoding is unavailable.");
        // An explicit selection is checked below. Avoid opening the same GPU twice on startup.
        if (HlgPlayback && sessionHlg == null && !UseVulkanAv1Decoder && videoCodecs.HlgDecoder?.Codecs.Count is not > 0 &&
            !ProbeHlgAv1Decoder() &&
            !ProbeHlgHevcDecoder())
            throw new NotSupportedException("No supported HLG video decoder is available.");
        if (HlgPlayback && sessionHlg == null && videoCodecs.HlgDecoder is { } selected)
        {
            foreach (var codec in selected.Codecs)
            {
                ValidateHlgSelection(codec);
                if (!selected.IsAvailable(codec))
                    throw new NotSupportedException($"The selected {codec} HLG decoder is unavailable.");
            }
        }
        // A native decoder probe can finish after the caller has canceled startup.
        startup.ThrowIfCancellationRequested();
        PlaybackError = null;
        stop = new CancellationTokenSource();
        CancellationToken token = stop.Token;
        statistics = null;
        state = initial;
        worker = Task.Run(async () =>
        {
            try { await receive(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (EndOfStreamException error) { if (ready is { Task.IsCompleted: false }) PlaybackError = error; }
            catch (Exception error)
            {
                PlaybackError = error;
                System.Diagnostics.Trace.TraceWarning("RTMP input failed ({0}).", error.GetType().Name);
                state = RtmpInputState.Failed;
            }
            finally
            {
                mediaEvents.ColorInfo = null;
                playback.Clear();
                if (state != RtmpInputState.Failed)
                    state = RtmpInputState.Stopped;
            }
        });
    }

    private static bool IsInputError(Exception error) => error is IOException or SocketException or
        InvalidDataException or NotSupportedException or COMException or OperationCanceledException or DllNotFoundException or EntryPointNotFoundException;

    private string[] PlaybackFourCc() =>
        BuildPlaybackFourCc(HlgPlayback, UseVulkanAv1Decoder, videoCodecs, sessionHlg);

    internal static string[] GetPlaybackFourCc(DecodedMediaPlayback? playback = null, bool hlg = false,
        bool useVulkanAv1 = false, VideoCodecRegistry? registry = null) =>
        BuildPlaybackFourCc(hlg, useVulkanAv1, registry ?? VideoCodecRegistry.Shared, null);

    private static string[] BuildPlaybackFourCc(bool hlg, bool useVulkanAv1, VideoCodecRegistry registry,
        (bool Hevc, bool Av1)? verified)
    {
        var codecs = new List<string>(7);
        bool av1Available;
        if (hlg)
        {
            if (verified?.Hevc ?? registry.HasHlgDecoder(VideoStreamCodec.HevcAnnexB))
                codecs.Add("hvc1");
            av1Available = verified?.Av1 ?? (useVulkanAv1 ? Codecs.VulkanVideo.VulkanAv1Decoder.IsSupported()
                : registry.HasHlgDecoder(VideoStreamCodec.Av1));
        }
        else
        {
            if (registry.HasRegisteredDecoder(VideoStreamCodec.H264AnnexB) ||
#if WINDOWS
                OperatingSystem.IsWindows() ||
#else
                SoftwareVideoCodecs.CanDecode(VideoStreamCodec.H264AnnexB) ||
                Codecs.VideoToolbox.VideoToolboxDecoderFactory.IsLibraryAvailable() ||
#endif
                registry.HasAutomaticAvcHardware())
                codecs.Add("avc1");
            if (registry.HasRegisteredDecoder(VideoStreamCodec.HevcAnnexB) ||
#if WINDOWS
                (OperatingSystem.IsWindows() && Mf.HasHevcDecoder()) ||
#else
                SoftwareVideoCodecs.CanDecode(VideoStreamCodec.HevcAnnexB) ||
                Codecs.VideoToolbox.VideoToolboxDecoderFactory.IsLibraryAvailable() ||
#endif
                registry.HasAutomaticHevcHardware())
                codecs.Add("hvc1");
#if WINDOWS
            av1Available = useVulkanAv1 ? VulkanAv1Decoder.IsLibraryAvailable() :
                SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Av1);
#else
            av1Available = useVulkanAv1 || Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported ||
                SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Av1);
#endif
            bool vpxAvailable = SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Vp9);
            if (registry.HasRegisteredDecoder(VideoStreamCodec.Vp8) || vpxAvailable)
                codecs.Add("vp08");
            if (registry.HasRegisteredDecoder(VideoStreamCodec.Vp9) || vpxAvailable)
                codecs.Add("vp09");
        }
        if (av1Available || (!hlg && !useVulkanAv1 && (registry.HasRegisteredDecoder(VideoStreamCodec.Av1) ||
            registry.HasAutomaticAv1Hardware())))
            codecs.Add("av01");
        if (AudioCodecRegistry.Shared.HasRegisteredDecoder(AudioStreamCodec.Opus) ||
            AudioCodecRegistry.IsOpusDecoderAvailable)
            codecs.Add("Opus");
#if !WINDOWS
        if (AudioCodec.IsAacDecoderAvailable)
#endif
            codecs.Add("mp4a");
        return codecs.ToArray();
    }

    private void ReadMedia(Func<CancellationToken, Task<RtmpChunks.Message>> read, Func<uint, bool> stream,
        CancellationToken token, MediaTrafficCounter media, RtmpChunks? server = null,
        TaskCompletionSource? ready = null, CancellationToken startup = default)
    {
        // A new publisher can send audio before its first decodable video keyframe.
        playback.Clear();
        // Keep synchronous Media Foundation transforms on their creating thread.
        using var decoder = new RtmpMediaDecoder(playback, (type, bytes) =>
        {
            if (type is 8 or 9)
            {
                // Includes FLV sub-tags when a relay starts with an aggregate instead of Play.Start.
                MarkReady();
                media.Add(type == 9, bytes);
            }
        }, videoCodecs, HlgPlayback, UseVulkanAv1Decoder)
        {
            VideoTrackId = VideoTrackId,
            AudioTrackId = AudioTrackId,
            Cancellation = token,
            TimestampReceived = (video, stamp, nanos) => mediaEvents.OnTimestamp(this, video, stamp, nanos),
            ColorInfoChanged = (info, stamp, nanos) => mediaEvents.OnColor(this, info, stamp, nanos)
        };
        long acknowledged = 0;
        bool inputStarted = server is not null;
        while (!token.IsCancellationRequested)
        {
            RtmpChunks.Message message;
            try
            {
                message = read(ready is { Task.IsCompleted: false } ? startup : token).GetAwaiter().GetResult();
            }
            catch (EndOfStreamException) when (!token.IsCancellationRequested)
            {
                decoder.Drain(token);
                throw;
            }
            if (server is not null)
            {
                ApplyChunkControl(server, message);
                if (server.BytesReceived - acknowledged >= AckWindow)
                {
                    acknowledged = server.BytesReceived;
                    byte[] ack = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(ack, unchecked((uint)acknowledged));
                    server.WriteAsync(2, 3, 0, 0, ack, token).GetAwaiter().GetResult();
                }
            }
            if (message.Type is 20 or 17)
            {
                var command = DecodeCommand(message);
                string? status = command.OfType<Dictionary<string, object?>>().LastOrDefault()?.GetValueOrDefault("code") as string;
                if (command.FirstOrDefault() is "closeStream" or "deleteStream" ||
                    status is "NetStream.Play.Stop" or "NetStream.Play.Complete")
                {
                    decoder.Drain(token);
                    return;
                }
                if (command.FirstOrDefault() is "_error" ||
                    status is "NetStream.Play.StreamNotFound" or "NetStream.Play.Failed")
                    throw new IOException("RTMP playback failed.");
                if (status == "NetStream.Play.Start")
                    MarkReady();
            }
            else if (stream(message.StreamId))
            {
                if (message.Type is 8 or 9 or 22)
                    NotifyInputStarted();
                decoder.Push(message);
            }
        }

        void NotifyInputStarted()
        {
            if (inputStarted)
                return;
            inputStarted = true;
            playback.NotifyInputStarted();
        }

        void MarkReady()
        {
            if (ready is { Task.IsCompleted: false })
            {
                state = RtmpInputState.Connected;
                ready.TrySetResult();
            }
        }
    }

    private const int AckWindow = 2_500_000;

    private static async Task AcceptHandshake(NetworkStream stream, CancellationToken token)
    {
        const int size = 1536;
        byte[] hello = new byte[size + 1];
        await stream.ReadExactlyAsync(hello, token).ConfigureAwait(false);
        if (hello[0] != 3)
            throw new InvalidDataException("Unsupported RTMP handshake.");
        byte[] response = new byte[1 + size * 2];
        response[0] = 3;
        RandomNumberGenerator.Fill(response.AsSpan(9, size - 8));
        hello.AsSpan(1).CopyTo(response.AsSpan(1 + size));
        await stream.WriteAsync(response, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(hello.AsMemory(0, size), token).ConfigureAwait(false);
    }

    private async Task AcceptPublish(RtmpChunks chunks, CancellationToken token)
    {
        bool connected = false;
        bool created = false;
        while (true)
        {
            var message = await chunks.ReadAsync(token).ConfigureAwait(false);
            ApplyChunkControl(chunks, message);
            if (message.Type is not (20 or 17))
                continue;
            var fields = DecodeCommand(message);
            if (fields.Count < 2 || fields[1] is not double transaction)
                continue;
            switch (fields[0])
            {
                case "connect" when !connected:
                    byte[] window = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(window, AckWindow);
                    await chunks.WriteAsync(2, 5, 0, 0, window, token).ConfigureAwait(false);
                    var capabilities = new Dictionary<string, object?>
                    {
                        ["level"] = "status",
                        ["code"] = "NetConnection.Connect.Success",
                        ["objectEncoding"] = 0d
                    };
                    if (fields.Count > 2 && fields[2] is Dictionary<string, object?> peer &&
                        (peer.ContainsKey("fourCcList") || peer.ContainsKey("videoFourCcInfoMap") ||
                         peer.ContainsKey("audioFourCcInfoMap") || peer.ContainsKey("capsEx")))
                    {
                        capabilities["capsEx"] = RtmpModEx.Capabilities | RtmpMultitrack.Capability;
                        capabilities["videoFunction"] = HlgPlayback ? 6 : 4;
                        string[] fourCc = PlaybackFourCc();
                        capabilities["videoCodecs"] = fourCc.Contains("avc1") ? 0x80 : 0;
                        capabilities["audioCodecs"] = fourCc.Contains("mp4a") ? 0x400 : 0;
                        if (fourCc.Length > 0)
                            capabilities["fourCcList"] = fourCc;
                        foreach (var group in fourCc.GroupBy(codec => codec is "Opus" or "mp4a"))
                            capabilities[group.Key ? "audioFourCcInfoMap" : "videoFourCcInfoMap"] =
                                group.ToDictionary(codec => codec, _ => (object?)1d);
                    }
                    await Send(0, "_result", transaction, new Dictionary<string, object?> { ["fmsVer"] = "FMS/3,5,7,7009" },
                        capabilities).ConfigureAwait(false);
                    connected = true;
                    break;
                case "createStream" when connected:
                    await Send(0, "_result", transaction, null, 1d).ConfigureAwait(false);
                    created = true;
                    break;
                case "releaseStream" or "FCPublish" when connected:
                    await Send(0, "_result", transaction, null, null).ConfigureAwait(false);
                    break;
                case "publish" when created && message.StreamId == 1 && fields.Count >= 4 && fields[3] is string { Length: > 0 }:
                    await Send(1, "onStatus", 0d, null,
                        new Dictionary<string, object?> { ["level"] = "status", ["code"] = "NetStream.Publish.Start" }).ConfigureAwait(false);
                    return;
                case "play":
                    throw new NotSupportedException("The local RTMP input accepts publishers.");
            }
        }

        Task Send(uint streamId, params object?[] fields) =>
            chunks.WriteAsync(3, 20, streamId, 0, RtmpAmf0.Encode(fields), token);
    }

    private static void ApplyChunkControl(RtmpChunks chunks, RtmpChunks.Message message)
    {
        if (message.Type == 1 && message.Payload.Length == 4)
            chunks.SetReceiveSize(BinaryPrimitives.ReadUInt32BigEndian(message.Payload));
        if (message.Type == 2 && message.Payload.Length == 4)
            chunks.Abort(BinaryPrimitives.ReadUInt32BigEndian(message.Payload));
    }

    private static List<object?> DecodeCommand(RtmpChunks.Message message) =>
        message.Type == 20 ? RtmpAmf0.Decode(message.Payload) :
        message.Payload is [0, ..] ? RtmpAmf0.Decode(message.Payload.AsSpan(1)) : [];

    public ScreenFrame? GetVideo() => playback.ReadVideo();
    ScreenFrame? IBufferedPlayback.ReadVideo(PlaybackVideoReader reader) => playback.ReadVideo(reader);
    object? IBufferedPlayback.ReadVideoIdentity() => playback.ReadVideoIdentity();
    ScreenAudioFrame? IManagedPlaybackClock.GetManagedAudio(long firstSample, int samplesPerChannel) =>
        playback.ReadAudio(firstSample, samplesPerChannel, managedClock: true);

    public ScreenAudioFrame? GetAudio(long firstSample, int count) => playback.ReadAudio(firstSample, count);

    public async ValueTask DisposeAsync()
    {
        if (stop is not null)
        {
            try
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await worker!.ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
                stop = null;
                state = RtmpInputState.Stopped;
            }
        }
        state = RtmpInputState.Stopped;
    }
}
