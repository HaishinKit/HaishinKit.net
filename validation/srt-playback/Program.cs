using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming;

if (args is ["--opus"])
{
    await OpusPlaybackCheck.Run();
    return;
}

if (args is ["--avc-recovery"])
{
    await AvcRecoveryCheck.Run();
    return;
}

if (args is ["--hevc-drain"])
{
    await HevcDrainCheck.Run();
    return;
}

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] is not ("--verify-reset" or "--session"))
    throw new ArgumentException("Pass --opus, --avc-recovery, --hevc-drain or a single-program H.264/Opus MPEG-TS fixture and optionally --session or --verify-reset.");

bool verifyReset = args.Contains("--verify-reset");
bool viaSession = args.Contains("--session");
if (Environment.GetEnvironmentVariable("HK_OPENH264_TEST_LIBRARY") is { } nativePath)
{
    NativeLibrary.SetDllImportResolver(typeof(OpenH264Codec).Assembly, (name, _, _) =>
        name == "hkopenh264" ? NativeLibrary.Load(nativePath) : IntPtr.Zero);
}
var observer = new PlaybackObserver();
Trace.Listeners.Add(new ConsoleTraceListener(useErrorStream: true));
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var cancellation = timeout.Token;
byte[] transportStream = File.ReadAllBytes(args[0]);
if (transportStream.Length == 0 || transportStream.Length % 188 != 0)
    throw new InvalidDataException("Expected complete MPEG-TS packets.");
if (verifyReset)
    transportStream = DropFirstVideoContinuation(transportStream);

var registry = new VideoCodecRegistry();
var registeredDecoder = new TrackingDecoderFactory(usePlatformDefault: viaSession);
if (viaSession) registry.Register(registeredDecoder);
var registeredAudio = new TrackingAudioFactory("validation");
if (verifyReset)
{
    AudioCodecRegistry.Shared.Register(new TrackingAudioFactory("unavailable", available: false));
    AudioCodecRegistry.Shared.Register(registeredAudio);
    AudioCodecRegistry.Shared.Register(new TrackingAudioFactory("lower-priority"));
    registry.Register(new TrackingDecoderFactory("unavailable", available: false));
    registry.Register(registeredDecoder);
    registry.Register(new TrackingDecoderFactory("lower-priority"));
    if (registry.Factories.Count != 3)
        throw new InvalidOperationException("Unexpected video decoder registrations.");
}
await using var session = viaSession
    ? StreamSessionFactory.CreateSrtListenerSession(IPAddress.Loopback, 0, videoCodecs: registry) : null;
await using var listener = viaSession ? null : new SrtListener(registry) { PlaybackObserver = observer };
IPEndPoint endpoint;
if (session is not null)
{
    session.PlaybackObserver = observer;
    await session.ConnectAsync(cancellation);
    endpoint = session.LocalEndpoint!;
}
else
{
    listener!.Start(IPAddress.Loopback, 0);
    while (listener.Endpoint is null)
    {
        if (listener.State == SrtInputState.Failed)
            throw new IOException("Unable to bind the SRT listener.");
        await Task.Delay(20, cancellation);
    }
    endpoint = listener.Endpoint;
}

using var publisher = SrtSocket.Connect(endpoint, new SrtCallerOptions());
Task publish = Task.Run(async () =>
{
    for (int pass = 0; pass < (verifyReset ? 2 : 1); pass++)
    {
        for (int offset = 0; offset < transportStream.Length; offset += SrtSocket.PayloadBytes)
        {
            cancellation.ThrowIfCancellationRequested();
            publisher.Send(transportStream.AsSpan(offset, Math.Min(SrtSocket.PayloadBytes, transportStream.Length - offset)));
            await Task.Delay(4, cancellation);
        }
    }
}, cancellation);

try
{
    IStreamPlayback playback = (IStreamPlayback?)session ?? listener!;
    long audioSample = 0;
    while (true)
    {
        if (publish.IsFaulted)
            await publish;
        if (listener?.State == SrtInputState.Failed || session?.PlaybackState == StreamPlaybackState.Failed)
            throw new IOException("SRT playback failed before emitting media.");
        var frame = playback.GetVideo();
        var audio = playback.GetAudio(audioSample, 1024);
        if (audio is not null)
            audioSample += 1024;
        if ((!verifyReset || observer.SawReset) && frame is { Width: 160, Height: 96, Pixels.Length: 23040 } &&
            audio is { Channels: 2, Samples.Length: 2048 } pcm && ContainsSignal(pcm.Samples.Span))
        {
            if (viaSession && registeredDecoder.Created != 1)
                throw new InvalidOperationException("The session did not select the input-specific SRT decoder.");
            if (verifyReset && (registeredDecoder.Created != 1 || !registeredDecoder.ResetBeforeFirstPush || registeredDecoder.Resets < 2))
                throw new InvalidOperationException("The registered decoder did not receive the SRT reset.");
            if (verifyReset && registeredAudio.Created < 2)
                throw new InvalidOperationException("The registered Opus decoder was not selected before and after the reset.");
            Console.WriteLine(verifyReset ? "SRT resumed NV12 and PCM after a timestamp reset." :
                "SRT decoded 160x96 NV12 and non-silent stereo PCM16.");
            break;
        }
        await Task.Delay(15, cancellation);
    }
}
finally
{
    await timeout.CancelAsync();
    try { await publish; }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    // Stop receiving before closing the sender mid-PES, so a partial final picture is not drained.
    if (session is not null) await session.CloseAsync();
    else await listener!.DisposeAsync();
}

static byte[] DropFirstVideoContinuation(byte[] transport)
{
    const int packetLength = 188;
    int videoPid = -1;
    for (int offset = 0; offset < transport.Length; offset += packetLength)
    {
        var packet = transport.AsSpan(offset, packetLength);
        if ((packet[3] & 0x10) == 0)
            continue;
        int pid = ((packet[1] & 0x1f) << 8) | packet[2];
        bool start = (packet[1] & 0x40) != 0;
        if (pid == videoPid)
        {
            if (start)
                break;
            return [.. transport.AsSpan(0, offset), .. transport.AsSpan(offset + packetLength)];
        }
        if (videoPid < 0 && start)
        {
            int payload = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
            if (payload <= packetLength - 4 && packet[payload..].StartsWith(new byte[] { 0, 0, 1 }) &&
                (packet[payload + 3] & 0xf0) == 0xe0)
                videoPid = pid;
        }
    }
    throw new InvalidDataException("Expected a multi-packet first video PES to test initial discontinuity.");
}

static bool ContainsSignal(ReadOnlySpan<short> samples)
{
    foreach (short sample in samples)
        if (sample != 0)
            return true;
    return false;
}

sealed class PlaybackObserver : IStreamPlaybackObserver
{
    private TimeSpan lastVideo;
    private volatile bool reset;
    public bool SawReset => reset;

    public void OnVideoFrame(TimeSpan position)
    {
        if (lastVideo - position > TimeSpan.FromSeconds(2))
            reset = true;
        lastVideo = position;
    }

    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
}

sealed class TrackingDecoderFactory(string identifier = "validation", bool available = true, bool usePlatformDefault = false) : IVideoDecoderFactory
{
    private int created, resets;
    private volatile bool resetBeforeFirstPush;
    public bool ResetBeforeFirstPush => resetBeforeFirstPush;
    public int Created => Volatile.Read(ref created);
    public int Resets => Volatile.Read(ref resets);
    public string Identifier => identifier;
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];

    public bool IsAvailable(VideoStreamCodec codec) => available;

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (identifier != "validation")
            throw new InvalidOperationException("The wrong registered decoder was selected.");
        Interlocked.Increment(ref created);
        // Verify recovery without the automatic decoder's own SPS/PPS cache.
        string? backend = usePlatformDefault ? null :
            OperatingSystem.IsMacOS() ? "video-toolbox" :
            OperatingSystem.IsWindows() ? "media-foundation" : "openh264";
        var decoder = new VideoCodecRegistry().CreateDecoder(codec, output, backend);
        return new TrackedDecoder(decoder, () => Interlocked.Increment(ref resets),
            () => resetBeforeFirstPush = Resets > 0);
    }

    private sealed class TrackedDecoder(IVideoDecoder decoder, Action onReset, Action beforeFirstPush) : IVideoDecoder
    {
        private bool pushed;
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            if (!pushed)
            {
                beforeFirstPush();
                pushed = true;
            }
            decoder.Push(data, presentationTime, decodeTime);
        }
        public void Reset()
        {
            decoder.Reset();
            onReset();
        }
        public void Drain() => decoder.Drain();
        public void Dispose() => decoder.Dispose();
    }
}

sealed class TrackingAudioFactory(string identifier, bool available = true) : IAudioDecoderFactory
{
    private readonly AudioCodecRegistry defaults = new();
    private int created;
    public int Created => Volatile.Read(ref created);
    public string Identifier => identifier;
    public IReadOnlyCollection<HaishinKit.Streaming.AudioStreamCodec> Codecs => [HaishinKit.Streaming.AudioStreamCodec.Opus];
    public bool IsAvailable(HaishinKit.Streaming.AudioStreamCodec codec) => available;

    public IAudioDecoder Create(HaishinKit.Streaming.AudioStreamCodec codec)
    {
        if (identifier != "validation")
            throw new InvalidOperationException("The wrong registered audio decoder was selected.");
        var decoder = defaults.CreateDecoder(codec, "libopus");
        Interlocked.Increment(ref created);
        return decoder;
    }
}
