using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming.WebRtc;

// The synchronous decoder finishes emitting even after the receiver has stopped.
internal sealed class VideoCancellationCheck : IVideoDecoderFactory, IStreamPlaybackObserver
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private enum Stop { None, Create, Push, Observer, Drain, PushFailure, DrainFailure }
    private readonly Stop at;
    private readonly CancellationTokenSource stop;
    private readonly bool hlg;
    private readonly IOException failure = new("Decoder failure during stop.");
    private int observed, pushes, drains, disposed;
    private TimeSpan observedPts;

    private VideoCancellationCheck(Stop at, CancellationTokenSource stop, bool hlg)
        => (this.at, this.stop, this.hlg) = (at, stop, hlg);

    internal static async Task Run()
    {
        var packets = await RecordAvc();
        foreach (string route in new[] { "srt", "avc", "avc1", "hvc1", "av01", "vp08", "vp09" })
        foreach (Stop at in Enum.GetValues<Stop>())
        {
            using var stop = new CancellationTokenSource();
            var test = new VideoCancellationCheck(at, stop, route == "hvc1");
            test.Check(route, packets);
        }
        Console.WriteLine("PASS: SRT AVC and RTMP AVC, HEVC HLG, AV1, VP8 and VP9 cancellation, drain, cleanup and playback reuse.");

        AudioCodecRegistry.Shared.Register(new UnusedOpus());
        foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9 })
        foreach (var at in new[] { Stop.None, Stop.Create, Stop.Push, Stop.Observer, Stop.PushFailure })
        {
            using var stop = new CancellationTokenSource();
            new VideoCancellationCheck(at, stop, hlg: false).CheckWhep(codec);
        }
        Console.WriteLine("PASS: WHEP AVC, VP8 and VP9 cancellation during decoding and observer callbacks.");
    }

    private (object Playback, object Queue, VideoCodecRegistry Registry) Setup()
    {
        var registry = new VideoCodecRegistry { HlgDecoder = hlg ? this : null };
        registry.Register(this);
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(type, [48000, 2, TimeProvider.System])!;
        type.GetProperty("Observer", Hidden)!.SetValue(playback, this);
        object queue = type.GetField("video", Hidden)!.GetValue(playback)!;
        return (playback, queue, registry);
    }

    private void Check(string route, byte[] packets)
    {
        var (playback, queue, registry) = Setup();
        var type = playback.GetType();
        int Count() => (int)queue.GetType().GetProperty("Count")!.GetValue(queue)!;

        bool cancelled = false, failed = false;
        try
        {
            if (route == "srt")
            {
                var srt = typeof(SrtListener).Assembly.GetType("HaishinKit.Streaming.Srt.SrtPlaybackDecoder", true)!;
                using var receiver = (IDisposable)Activator.CreateInstance(srt, [playback, registry, (byte)0, (byte)0])!;
                srt.GetProperty("Cancellation", Hidden)!.SetValue(receiver, stop.Token);
                srt.GetMethod("Push")!.CreateDelegate<Action<ReadOnlySpan<byte>>>(receiver)(packets);
                srt.GetMethod("Finish")!.CreateDelegate<Action>(receiver)();
            }
            else PlayRtmp(route, playback, registry);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
        { cancelled = true; }
        catch (IOException error) when (error == failure) { failed = true; }

        int replacements = route == "hvc1" && at == Stop.None ? 1 : 0;
        if (failed != (at is Stop.PushFailure or Stop.DrainFailure) || cancelled != (at != Stop.None && !failed) ||
            disposed != 1 + replacements || pushes != (at == Stop.Create ? 0 : 1 + replacements) ||
            drains != (at is Stop.None or Stop.Drain or Stop.DrainFailure ? 1 : 0) || Count() != (at == Stop.None ? 2 + replacements : 0) ||
            observed != (at == Stop.None ? 2 + replacements : at == Stop.Observer ? 1 : 0))
            throw new IOException($"{route}/{at}: cancelled={cancelled}, failed={failed}, pushes={pushes}, drains={drains}, " +
                $"disposed={disposed}, observed={observed}, queued={Count()}.");

        // The same playback object can be used by the next publisher, even after a decoder failure.
        type.GetMethod("Clear")!.Invoke(playback, null);
        type.GetMethod("QueueVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback)(
            new(new byte[6], 2, 2), TimeSpan.Zero, TimeSpan.FromMilliseconds(40));
        if (Count() != 1) throw new IOException($"Leaked cancellation from {route}/{at}.");
    }

    private void CheckWhep(VideoStreamCodec codec)
    {
        var (playback, video, registry) = Setup();
        bool failed = false;
        byte[] key = codec switch
        {
            VideoStreamCodec.H264AnnexB => WhepAvcRecoveryCheck.First,
            VideoStreamCodec.Vp8 => [0, 0, 0, 0x9d, 1, 0x2a, 2, 0, 2, 0],
            VideoStreamCodec.Vp9 => [0x80, 0x49, 0x83, 0x42],
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };
        try { DecodeWhep(playback, registry, stop, codec, key); }
        catch (IOException error) when (error == failure) { failed = true; }

        int queued = (int)video.GetType().GetProperty("Count")!.GetValue(video)!;
        if (failed != (at == Stop.PushFailure) || disposed != 1 || drains != 0 ||
            pushes != (at == Stop.Create ? 0 : 1) || queued != (at == Stop.None ? 1 : 0) ||
            observed != (at is Stop.None or Stop.Observer ? 1 : 0) ||
            observed > 0 && observedPts != TimeSpan.FromMilliseconds(90))
            throw new IOException($"WHEP {codec}/{at}: failed={failed}, pushes={pushes}, drains={drains}, " +
                $"disposed={disposed}, observed={observed} at {observedPts}, queued={queued}.");
    }

    // Run the actual decode loop without creating a native peer or opening a network connection.
    internal static WhepPlayback DecodeWhep(object playback, VideoCodecRegistry registry, CancellationTokenSource stop,
        VideoStreamCodec codec, params byte[][] frames)
    {
        var input = new WhepInput();
        for (int i = 0; i < frames.Length; i++)
            input.Send(true, frames[i], i);
        input.Complete();
        return input.Decode(playback, registry, stop, codec);
    }

    internal sealed class UnusedOpus : IAudioDecoderFactory, IAudioDecoder
    {
        public string Identifier => "unused-opus";
        public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
        public bool IsAvailable(AudioStreamCodec codec) => true;
        public IAudioDecoder Create(AudioStreamCodec codec) => new UnusedOpus();
        public int SampleRate => 48000;
        public int PlaybackChannels => 2;
        public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> pcm, out int channels) =>
            throw new InvalidOperationException("Unexpected WHEP audio packet.");
        public void Reset() { }
        public void Dispose() { }
    }

    internal static IDisposable CreateRtmp(object playback, VideoCodecRegistry registry, bool hlg)
    {
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
#if WINDOWS
        // Skip the constructor's Media Foundation audio startup for cross-target checks.
        var receiver = (IDisposable)RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("<playback>P", Hidden)!.SetValue(receiver, playback);
        type.GetField("<videoCodecs>P", Hidden)!.SetValue(receiver, registry);
        type.GetField("<hlg>P", Hidden)!.SetValue(receiver, hlg);
        return receiver;
#else
        return (IDisposable)Activator.CreateInstance(type, [playback, null, registry, hlg, false])!;
#endif
    }

    private void PlayRtmp(string route, object playback, VideoCodecRegistry registry)
    {
        using var receiver = CreateRtmp(playback, registry, hlg);
        var type = receiver.GetType();
        // AV1 exercises the explicit EOF token separately from the in-band sequence token.
        if (route != "av01" || at != Stop.Drain)
            type.GetProperty("Cancellation", Hidden)!.SetValue(receiver, stop.Token);
        var decode = type.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
        void Feed(byte[] tag) => decode(9, 1000, tag);
        byte[] avc = [1, 66, 0, 30, 0xff, 0xe1, 0, 5, 0x67, 66, 0, 30, 1, 1, 0, 2, 0x68, 1];
        if (route == "avc")
        {
            Feed([0x17, 0, 0, 0, 0, .. avc]);
            Feed([0x17, 1, 0, 0, 0, 0, 0, 0, 1, 0x65]);
            Feed([0x17, 2, 0, 0, 0]);
        }
        else if (route == "hvc1")
        {
            Feed([0x90, .. "hvc1"u8, .. VideoDrainCheck.HevcRecord(1, 1)]);
            Feed([0x93, .. "hvc1"u8, 3, 0x26, 1, 0x80]);
            Feed([0x90, .. "hvc1"u8, .. VideoDrainCheck.HevcRecord(2, 4)]);
            if (drains != 0 || disposed != 0) throw new IOException("HEVC header drained the previous decoder.");
            decode(9, 1080, [0x93, .. "hvc1"u8, 0, 0, 0, 3, 0x26, 1, 0x80]);
        }
        else
        {
            if (route == "avc1")
            {
                Feed([0x90, .. "avc1"u8, .. avc]);
                Feed([0x93, .. "avc1"u8, 0, 0, 0, 1, 0x65]);
            }
            else if (route is "vp08" or "vp09")
            {
                ReadOnlySpan<byte> id = route == "vp08" ? "vp08"u8 : "vp09"u8;
                Feed([0x90, .. id, 0, 0, 0x83, 2, 2, 1, 0, 0]);
                Feed([0x91, .. id, 1]);
            }
            else
            {
                Feed([0x90, .. "av01"u8, 0x81, 0, 0, 0]);
                Feed([0x93, .. "av01"u8, 1]);
            }
            type.GetMethod("Drain", Hidden)!.CreateDelegate<Action<CancellationToken>>(receiver)(stop.Token);
        }
    }

    private static async Task<byte[]> RecordAvc()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new TransportStreamRecording(path);
            await output.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 160, 96, 25, default),
                new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 })), default);
            await output.SendVideoAsync(new(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.Zero), default);
            await output.CloseAsync(default);
            return File.ReadAllBytes(path);
        }
        finally { File.Delete(path); }
    }

    public string Identifier => "synchronous";
    public IReadOnlyCollection<VideoStreamCodec> Codecs =>
        [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9];
    public bool IsAvailable(VideoStreamCodec codec) => true;
    // Simulate the ownership transfer used by built-in decoders.
    internal static VideoDecoderOutput OwnedOutput(VideoDecoderOutput output)
    {
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var sink = type.GetMethod("Receiver", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [output])
            ?? throw new IOException("The playback callback no longer supports picture reuse.");
        return type.GetMethod("AddOwnedVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(sink);
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.Av1) output = OwnedOutput(output);
        if (at == Stop.Create) stop.Cancel();
        return new Decoder(this, output);
    }
    public void OnVideoFrame(TimeSpan time)
    {
        observed++;
        observedPts = time;
        if (at == Stop.Observer) stop.Cancel();
    }
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }

    private sealed class Decoder(VideoCancellationCheck test, VideoDecoderOutput output) : IVideoDecoder
    {
        private TimeSpan pending;
        private void Emit(TimeSpan pts) => output(test.hlg
            ? new ScreenFrame(new byte[12], 2, 2) { Format = VideoLayerFormat.P010HlgBt2020 }
            : new ScreenFrame(new byte[6], 2, 2), pts, TimeSpan.FromMilliseconds(40));

        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            test.pushes++;
            if (test.at is Stop.Push or Stop.PushFailure) test.stop.Cancel();
            if (test.at == Stop.PushFailure) throw test.failure;
            pending = pts + TimeSpan.FromMilliseconds(40);
            if (test.at is not (Stop.Drain or Stop.DrainFailure)) Emit(pts);
            if (test.at == Stop.Observer) Emit(pending);
        }
        public void Drain()
        {
            test.drains++;
            if (test.at is Stop.Drain or Stop.DrainFailure) test.stop.Cancel();
            if (test.at == Stop.DrainFailure) throw test.failure;
            Emit(pending);
        }
        public void Reset() { }
        public void Dispose() => test.disposed++;
    }
}
