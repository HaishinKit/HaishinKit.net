using System.Net;
using System.Net.Sockets;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Opus;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

if (args is ["--aac-sequence-end"])
{
    AacSequenceCheck.Run();
    return;
}
if (args is ["--video-cancellation"])
{
    await VideoCancellationCheck.Run();
    return;
}
if (args is ["--whep-avc-recovery"])
{
    WhepAvcRecoveryCheck.Run();
    WhepVideoReuseCheck.Run();
    return;
}
if (args is ["--whep-frame-queue"])
{
    WhepFrameQueueCheck.Run();
    return;
}
if (args is ["--opus-playback"])
{
    OpusPlaybackModeCheck.Run();
    return;
}
if (args is ["--whep-vpx-reuse"])
{
    WhepVpxReuseCheck.Run();
    return;
}
if (args is ["--vp9-colors" or "--vp9-legacy"])
{
    Vp9ColorCheck.Run(args[0] == "--vp9-legacy");
    return;
}
if (args is ["--avc-drain" or "--hevc-drain" or "--enhanced-drain"])
{
    VideoDrainCheck.Run(args[0]);
    return;
}

if (args.Length is < 1 or > 2)
    throw new ArgumentException("Pass --aac-sequence-end, --video-cancellation, --whep-avc-recovery, --whep-frame-queue, --opus-playback, --whep-vpx-reuse, --vp9-colors, --vp9-legacy, --avc-drain, --hevc-drain, --enhanced-drain or a directory of numbered Annex B access units and optionally a local RTMP server URL.");

string[] accessUnits = Directory.GetFiles(args[0], "*.h264").Order(StringComparer.Ordinal).ToArray();
if (accessUnits.Length < 60)
    throw new InvalidDataException("Expected at least 60 H.264 access units.");

string? destination = args.Length == 2 ? args[1] : null;
int frameRate = Environment.GetEnvironmentVariable("HK_RTMP_TEST_FPS") switch
{
    "120" => 120,
    null or "30" => 30,
    _ => throw new ArgumentException("HK_RTMP_TEST_FPS must be 30 or 120.")
};
await using (var input = new RtmpInput())
    await RunLoopback(input);
var registry = new VideoCodecRegistry();
var tracking = new TrackingFactory();
registry.Register(tracking);
await using (var input = new RtmpInput(registry))
    await RunLoopback(input, tracking);

async Task RunLoopback(RtmpInput input, TrackingFactory? factory = null)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var cancellation = timeout.Token;
    var observer = new TimestampObserver();
    input.PlaybackObserver = observer;
    var color = new TaskCompletionSource<RtmpColorInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stamp = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    input.ColorInfoChanged += (_, e) => color.TrySetResult(e.ColorInfo);
    input.TimestampReceived += (_, e) =>
    {
        if (e.IsVideo) stamp.TrySetResult(e.TimestampNanoseconds);
    };
    int port = destination is null ? ReservePort() : 0;
    if (destination is null)
        input.Listen(port);
    string url = destination ?? $"rtmp://127.0.0.1:{port}/live/test";
    using var opus = new OpusEncoder();
    var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, frameRate, default), opus.GetStreamFormat());
    var initial = destination == null ? new RtmpColorInfo { ColorConfig = new(8, 1, 1, 1) } : null;
    using var publisher = await Connect(url, format, initial, cancellation);
    var pcm = new short[OpusEncoder.FrameSamples * 2];
    for (int sample = 0; sample < OpusEncoder.FrameSamples; sample++)
        pcm[2 * sample] = pcm[2 * sample + 1] = (short)(Math.Sin(2 * Math.PI * 440 * sample / 48_000) * 8000);

    int audioPacket = 0;
    long readSample = 0;
    ScreenFrame? previousFrame = null;
    int videoFrames = 0;
    bool audioSeen = false;
    for (int frame = 0; frame < accessUnits.Length && !(videoFrames >= 3 && audioSeen); frame++)
    {
        var pts = TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / frameRate);
        await publisher.SendVideoAsync(new(File.ReadAllBytes(accessUnits[frame]), pts)
            { NanosecondRemainder = 77 }, cancellation);
        while (TimeSpan.FromMilliseconds(audioPacket * 20) <= pts)
        {
            await publisher.SendAudioAsync(new(opus.Encode(pcm), TimeSpan.FromMilliseconds(audioPacket * 20)), cancellation);
            audioPacket++;
        }
        // A relay may need several packets to discover the published tracks.
        if (destination is not null && frame > 0 && frame % 10 == 0 && !input.IsRunning)
        {
            await input.DisposeAsync();
            input.Play(url);
        }
        await Task.Delay(1000 / frameRate, cancellation);
        if (input.GetVideo() is { Width: 160, Height: 96, Pixels.Length: 23040 } video &&
            !ReferenceEquals(video, previousFrame) && HasPictureContent(video.Pixels.Span))
        {
            previousFrame = video;
            videoFrames++;
        }
        int samplesPerFrame = OpusEncoder.SampleRate / frameRate;
        if (input.GetAudio(readSample, samplesPerFrame) is { Channels: 2 } audio &&
            audio.Samples.Length == samplesPerFrame * 2)
        {
            audioSeen |= HasAudioSignal(audio.Samples.Span);
            readSample += samplesPerFrame;
        }
    }

    if (videoFrames < 3 || !audioSeen || factory is { Created: not 1 })
        throw new InvalidOperationException($"RTMP playback failed: {input.State}, videoFrames={videoFrames}, audio={audioSeen}, created={factory?.Created}.");
    if (destination == null)
    {
        if (await color.Task.WaitAsync(cancellation) != initial || input.ReceivedColorInfo != initial ||
            await stamp.Task.WaitAsync(cancellation) != 77 || !observer.FractionalVideo)
            throw new InvalidDataException("Color information or sub-millisecond video time was lost.");
        Console.WriteLine("PASS: colorInfo, exact wire nanoseconds and decoded sub-millisecond timing.");
    }
    Console.WriteLine(destination is null ? "Listen loopback passed." : "Play loopback passed.");
    Console.WriteLine(factory is not null
        ? "RTMP decoded H.264 and Opus with the registered H.264 decoder."
        : "RTMP decoded 160x96 NV12 and non-silent stereo PCM16 with the platform default decoder.");
}

static int ReservePort()
{
    var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    try { return ((IPEndPoint)reservation.LocalEndpoint).Port; }
    finally { reservation.Stop(); }
}

static async Task<RtmpStreamSession> Connect(string url, StreamPublishFormat format, RtmpColorInfo? color,
    CancellationToken cancellation)
{
    while (true)
    {
        var session = new RtmpStreamSession(url) { ColorInfo = color };
        try
        {
            await session.PublishAsync(format, cancellation);
            return session;
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
        {
            session.Dispose();
            await Task.Delay(30, cancellation);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
}

static bool HasPictureContent(ReadOnlySpan<byte> pixels)
{
    foreach (byte luma in pixels[..(160 * 96)])
        if (luma != pixels[0])
            return true;
    return false;
}

static bool HasAudioSignal(ReadOnlySpan<short> samples)
{
    foreach (short sample in samples)
        if (sample != 0)
            return true;
    return false;
}

sealed class TimestampObserver : IStreamPlaybackObserver
{
    public volatile bool FractionalVideo;
    public void OnVideoFrame(TimeSpan presentationTime)
    {
        if (presentationTime.Ticks % TimeSpan.TicksPerMillisecond != 0) FractionalVideo = true;
    }
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
}

sealed class TrackingFactory : IVideoDecoderFactory
{
    private int created;
    public int Created => Volatile.Read(ref created);
    public string Identifier => "rtmp-validation";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.H264AnnexB;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        var decoder = new VideoCodecRegistry().CreateDecoder(codec, output);
        Interlocked.Increment(ref created);
        return decoder;
    }
}
