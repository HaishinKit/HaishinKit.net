using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
#if !WINDOWS
if (OperatingSystem.IsMacOS() && args.Contains("--auto-hevc"))
{
    // Simulate a failed first session before testing a real Main10 decode.
    bool refuse = true;
    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(VideoCodecRegistry).Assembly,
        (name, _, _) => name == "hkvt" && refuse ? throw new DllNotFoundException("Transient VideoToolbox failure") : 0);
    var factory = VideoToolboxHevcHlgDecoder.Instance;
    Require(!factory.IsAvailable(VideoStreamCodec.HevcAnnexB), "Expected the first host check to fail.");
    refuse = false;
    Require(factory.IsAvailable(VideoStreamCodec.HevcAnnexB), "VideoToolbox cached a failed host check.");
    using var recovered = factory.Create(VideoStreamCodec.HevcAnnexB, (_, _, _) => { });
    Console.WriteLine("PASS VideoToolbox HEVC HLG host recovered after a transient probe failure");
}
#endif
try
{
    _ = new VideoCodecRegistry { HlgMaximumRetainedBytes = 0 };
    throw new InvalidOperationException("Invalid HLG retention budget accepted.");
}
catch (ArgumentOutOfRangeException) { }
var candidates = typeof(VideoCodecRegistry).GetMethod("HlgCandidates", BindingFlags.Instance | BindingFlags.NonPublic)!;
foreach (var codec in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
{
    var registry = new VideoCodecRegistry { HlgMaximumRetainedBytes = 12 };
    var routes = (IVideoDecoderFactory[])candidates.Invoke(registry, [codec])!;
    bool av1 = codec == VideoStreamCodec.Av1;
    var expected = new List<string>();
    if (OperatingSystem.IsMacOS())
        expected.Add(av1 ? "video-toolbox-av1-hlg" : "video-toolbox-hevc-hlg-hardware");
    else
    {
        if (OperatingSystem.IsWindows())
            expected.Add(av1 ? "media-foundation-av1-hlg" : "media-foundation-hevc-hlg");
        else expected.Add("vaapi-hlg");
        expected.Add("nvdec-hlg");
        if (av1) expected.Add("vulkan-av1");
    }
    Require(routes.Select(route => route.Identifier).SequenceEqual(expected) &&
        routes.All(route => route.Codecs.SequenceEqual([codec])), $"Incorrect {codec} HLG candidate order.");
}
Console.WriteLine("PASS automatic Main10 candidate order, codec isolation and retention guard");

foreach (bool available in new[] { true, false })
{
    var selected = new DecoderFactory { Available = available };
    var sdr = new DecoderFactory();
    var codecs = new VideoCodecRegistry { HlgDecoder = selected };
    codecs.Register(sdr);
    await using var input = new RtmpInput(codecs) { HlgPlayback = true };
    Require(input.ProbeHlgAv1Decoder() == available && input.ProbeHlgHevcDecoder() == available,
        "An explicit HLG selection was overridden by a built-in decoder.");
    // Inspect the same list used for play and the listener's connect response, including the empty case.
    var advertise = typeof(RtmpInput).GetMethod("PlaybackFourCc", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var advertised = (string[])advertise.Invoke(input, null)!;
    Require(advertised.Where(cc => cc is not ("Opus" or "mp4a")).Order()
        .SequenceEqual(available ? ["av01", "hvc1"] : Array.Empty<string>()),
        $"Unexpected HLG advertisements: {string.Join(", ", advertised)}");
    if (!available)
    {
        await using var listener = StreamSessionFactory.CreateRtmpListenerSession(0, codecs, rtmpHlgPlayback: true);
        try
        {
            await listener.ConnectAsync(token);
            throw new InvalidOperationException("An unavailable HLG selection started a listener.");
        }
        catch (NotSupportedException) { }
    }
    Require(sdr.Probes == 0 && sdr.Created == 0 && selected.Created == 0, "Probing crossed decoder registries or opened a decoder.");
    using var normal = codecs.CreateDecoder(VideoStreamCodec.Av1, (_, _, _) => { });
    Require(sdr.Created == 1 && selected.Created == 0, "Ordinary decoding used the HLG registration.");
}
Console.WriteLine("PASS HLG probes, FourCC advertisements, unavailable selection and SDR isolation");

// A selection overrides just one codec, leaving the other codec on its platform default.
await using (var standard = new RtmpInput(hlgPlayback: true))
{
    var hevc = new DecoderFactory { Codecs = [VideoStreamCodec.HevcAnnexB] };
    await using var input = new RtmpInput(new VideoCodecRegistry { HlgDecoder = hevc }) { HlgPlayback = true };
    bool av1 = standard.ProbeHlgAv1Decoder();
    var advertise = typeof(RtmpInput).GetMethod("PlaybackFourCc", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var formats = (string[])advertise.Invoke(input, null)!;
    Require(input.ProbeHlgAv1Decoder() == av1 && formats.Contains("av01") == av1 && formats.Contains("hvc1") &&
        hevc.Probes == 1, "A single HLG selection affected another codec.");
}

foreach (bool listen in new[] { true, false })
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var factory = new DecoderFactory { OnProbe = () => { entered.TrySetResult(); release.Task.Wait(token); } };
    var codecs = new VideoCodecRegistry { HlgDecoder = factory };
    await using var session = listen ? StreamSessionFactory.CreateRtmpListenerSession(0, codecs, rtmpHlgPlayback: true)
        : StreamSessionFactory.CreatePlaybackSession("rtmp://127.0.0.1:1/live/test", videoCodecs: codecs, rtmpHlgPlayback: true);
    try
    {
        var connecting = Task.Run(() => session.ConnectAsync(cancel.Token));
        await entered.Task.WaitAsync(token);
        cancel.Cancel();
        try
        {
            await connecting.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("Stalled probe started a session.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Require(factory.Created == 0, "Decoder opened during canceled startup.");
    }
    finally { release.TrySetResult(); }
}
Console.WriteLine("PASS cancellation during HLG decoder checks before listen and play");

// Leave a host initialization running after its caller times out. The next
// caller must reuse that operation, but recheck availability once it finishes.
{
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int calls = 0;
    Func<bool> check = () =>
    {
        int call = Interlocked.Increment(ref calls);
        entered.TrySetResult();
        release.Wait(token);
        return call > 1;
    };
    var type = typeof(VideoCodecRegistry).GetNestedType("HostProbe", BindingFlags.NonPublic)!;
    var host = Activator.CreateInstance(type, check)!;
    Task<bool> Start() => (Task<bool>)type.GetMethod("Start", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(host, null)!;
    var first = Start();
    try
    {
        await entered.Task.WaitAsync(token);
        try { await first.WaitAsync(new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        Require(ReferenceEquals(first, Start()), "Duplicated a blocked host probe.");
    }
    finally { release.Set(); }
    Require(!await first.WaitAsync(token) && await Start().WaitAsync(token) && calls == 2, "Cached a finished host probe.");
    Console.WriteLine("PASS canceled HLG host probe reused until completion and retried afterwards");
}

if (OperatingSystem.IsWindows())
{
    await using var input = new RtmpInput(hlgPlayback: true);
    bool available = await Task.Run(input.ProbeHlgHevcDecoder, token);
    var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        try { result.SetResult(input.ProbeHlgHevcDecoder()); }
        catch (Exception error) { result.SetException(error); }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    Require(await result.Task.WaitAsync(token) == available, "HEVC availability differed on STA and MTA.");
    Console.WriteLine($"PASS HLG HEVC probe on STA and MTA (available={available})");
}

if (args.Contains("--loopback"))
{
    foreach (var codec in new[] { VideoStreamCodec.Av1, VideoStreamCodec.HevcAnnexB })
        foreach (var mode in Enum.GetValues<Mode>())
            await Loopback(codec, mode, token);
}

if (args.Contains("--auto-av1")) await Loopback(VideoStreamCodec.Av1, null, token);
if (args.Contains("--auto-hevc")) await Loopback(VideoStreamCodec.HevcAnnexB, null, token);

static async Task Loopback(VideoStreamCodec codec, Mode? mode, CancellationToken token)
{
    var selected = mode.HasValue ? new DecoderFactory { Mode = mode.Value } : null;
    var sdr = new DecoderFactory();
    var codecs = new VideoCodecRegistry { HlgDecoder = selected };
    codecs.Register(sdr);
    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0, codecs, rtmpHlgPlayback: true);
    var observer = new Observer();
    receiver.PlaybackObserver = observer;
    await receiver.ConnectAsync(token);
    int port = (await receiver.WaitForLocalEndpointAsync(token))!.Port;

    // Main10 HLG keyframes. The HEVC fixture also appears in validation/linux-hevc-hlg.
    bool av1 = codec == VideoStreamCodec.Av1;
    byte[] picture = Convert.FromBase64String(av1
        ? "EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4="
        : "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
          "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
    byte[] config = av1 ? [0x81, 0, 0x4c, 0, .. picture[2..17]] : [];
    using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48000, 2, 96000));
    var format = new StreamPublishFormat(new(codec, av1 ? 160 : 96, av1 ? 96 : 64, 30, config), audio.GetStreamFormat());
    // Rejected frames cause an intentional peer disconnect. Send closeStream only for a valid stream.
    using var tx = new RtmpStreamSession($"rtmp://127.0.0.1:{port}/live/hlg");
    await tx.PublishAsync(format, token);
    await tx.SendVideoAsync(new(picture, TimeSpan.Zero) { IsKeyFrame = true }, token);
    if (selected != null) Require(await selected.Opened.Task.WaitAsync(token) == codec, "Wrong HLG codec selected.");
    if (mode is null or Mode.Valid)
    {
        short[] silence = new short[audio.SamplesPerFrame * 2];
        ScreenFrame? frame = null;
        for (int i = 1, sent = 0; frame == null && i < 90; i++)
        {
            await tx.SendVideoAsync(new(picture, TimeSpan.FromSeconds(i / 30d)) { IsKeyFrame = true }, token);
            while (sent <= i * 1600)
            {
                await tx.SendAudioAsync(new(audio.Encode(silence), TimeSpan.FromSeconds(sent / 48000d)), token);
                sent += audio.SamplesPerFrame;
            }
            await Task.Delay(20, token);
            receiver.GetAudio(i * 1600L, 1600);
            frame = receiver.GetVideo();
        }
        if (selected == null)
        {
            Require(frame != null && frame.Format == VideoLayerFormat.P010HlgBt2020 &&
                frame.Width == (av1 ? 160 : 96) && frame.Height == (av1 ? 96 : 64) &&
                frame.Pixels.Length == frame.Width * frame.Height * 3, "Missing automatic Main10 picture.");
            var layer = new VideoLayer(frame!.Pixels, frame.Width, frame.Height, 0, 0, frame.Width, frame.Height)
                { Format = frame.Format };
            using var retained = GpuPlaybackDecoderFactory.Retain(layer);
            Require(frame.Pixels.Span.IndexOfAnyExcept((byte)0) >= 0, "Empty automatic Main10 readback.");
            Console.WriteLine($"PASS {codec} automatic RTMP HLG {retained?.Storage.ToString() ?? "host"}");
        }
        else
            Require(frame is { Format: VideoLayerFormat.P010HlgBt2020, Width: 2, Height: 2 } &&
                frame.Pixels.Span.SequenceEqual(DecoderFactory.Pixels), "Missing or modified P010 frame.");
        await tx.CloseAsync(token);
    }
    while (receiver.PlaybackState != StreamPlaybackState.Listening) await Task.Delay(10, token);
    if (selected == null)
    {
        Require(observer.Frames > 0 && sdr.Created == 0 && sdr.Probes == 0, "Automatic HLG crossed into SDR.");
        return;
    }
    Require(selected.Probes == 2, "Selected codecs were probed again at startup or advertisement.");
    Require(selected.Created == 1 && sdr.Created == 0 && sdr.Probes == 0, "Unexpected fallback or duplicate decoder.");
    Require(selected.Disposed == (mode == Mode.CreateFailure ? 0 : 1), "Wrong decoder lifetime.");
    if (mode == Mode.Valid)
        Require(selected.Drains == 1 && selected.Pushed > 1 && observer.Frames == selected.Pushed,
            "A delayed frame was lost on disconnect.");
    else
        Require(selected.Drains == 0 && observer.Frames == 0 && selected.Pushed == (mode == Mode.CreateFailure ? 0 : 1),
            "Failed setup or malformed decoder output escaped into playback.");
    Console.WriteLine($"PASS {codec} RTMP HLG {mode}");
}

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

enum Mode { Valid, CreateFailure, Nv12, Truncated, OddWidth, Empty, Overflow }

sealed class Observer : IStreamPlaybackObserver
{
    public int Frames;
    public void OnVideoFrame(TimeSpan presentationTime) => Interlocked.Increment(ref Frames);
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
}

sealed class DecoderFactory : IVideoDecoderFactory
{
    public static readonly byte[] Pixels = [64, 84, 64, 84, 64, 84, 64, 84, 64, 120, 192, 170];
    public string Identifier => "test";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; init; } = [VideoStreamCodec.Av1, VideoStreamCodec.HevcAnnexB];
    public Action? OnProbe { get; init; }
    public bool Available { get; init; } = true;
    public Mode Mode { get; init; }
    public TaskCompletionSource<VideoStreamCodec> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Probes, Created, Pushed, Drains, Disposed;
    public bool IsAvailable(VideoStreamCodec codec)
    {
        OnProbe?.Invoke();
        Interlocked.Increment(ref Probes);
        return Available && Codecs.Contains(codec);
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        Interlocked.Increment(ref Created);
        Opened.TrySetResult(codec);
        if (Mode == Mode.CreateFailure) throw new NotSupportedException("Injected HLG setup failure.");
        return new Decoder(this, output);
    }

    private sealed class Decoder(DecoderFactory owner, VideoDecoderOutput output) : IVideoDecoder
    {
        private TimeSpan? pending;
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            if (data.IsEmpty) throw new InvalidDataException("Missing picture.");
            Interlocked.Increment(ref owner.Pushed);
            if (owner.Mode == Mode.Valid && pending.HasValue) Emit(pending.Value);
            pending = presentationTime;
            if (owner.Mode != Mode.Valid) Emit(presentationTime);
        }

        private void Emit(TimeSpan pts)
        {
            var frame = owner.Mode switch
            {
                Mode.Nv12 => new ScreenFrame(new byte[6], 2, 2),
                Mode.Truncated => P010(Pixels[..^1], 2, 2),
                Mode.OddWidth => P010(Pixels, 1, 4),
                Mode.Empty => P010([], 0, 0),
                Mode.Overflow => P010(Pixels, 65536, 65536),
                _ => P010(Pixels, 2, 2)
            };
            output(frame, pts, TimeSpan.FromSeconds(1d / 30));
        }

        private static ScreenFrame P010(byte[] pixels, int width, int height) =>
            new(pixels, width, height) { Format = VideoLayerFormat.P010HlgBt2020 };

        public void Drain()
        {
            Interlocked.Increment(ref owner.Drains);
            if (pending.HasValue) Emit(pending.Value);
            pending = null;
        }
        public void Reset() => pending = null;
        public void Dispose() => Interlocked.Increment(ref owner.Disposed);
    }
}
