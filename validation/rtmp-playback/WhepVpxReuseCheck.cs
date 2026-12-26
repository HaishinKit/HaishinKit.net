using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

internal sealed class WhepVpxReuseCheck(VideoStreamCodec codec, byte[] first, byte[] second, byte[] small, byte[] odd)
    : TimeProvider, IStreamPlaybackObserver
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type Sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
    private readonly VideoCodecRegistry registry = new();
    private readonly List<TimeSpan> observed = new(256);
    private CancellationTokenSource? stopOnPicture;
    private long now, before, allocated;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => now;

    internal static void Run()
    {
        AudioCodecRegistry.Shared.Register(new VideoCancellationCheck.UnusedOpus());
        // libvpx keyframes: two different 160x96 YUV triples, 64x48 gray and 159x95 gray.
        new WhepVpxReuseCheck(VideoStreamCodec.Vp8,
            Convert.FromBase64String("8AUAnQEqoABgAABHCIWFiIWEiAICAnWqA/gCBpoT4Iaqk13EOqpNdxDqqTXcQ6qk13EOqpNdxBgA/v6ldP/3sF92C+7Bf7Mf/3un+90/3un/72SA"),
            Convert.FromBase64String("8AUAnQEqoABgAABHCIWFiIWEiAICAnWqA/gCBpoT4Iaqk13EOqpNdxDqqTXcQ6qk13EOqpNdxBgA/v6kev/6jZ+o2fqNn/qNn/zYFc1z7mg="),
            Convert.FromBase64String("kAIAnQEqQAAwAABHCIWFiIWEiAICAAYZwTQLJPnAAA=="),
            Convert.FromBase64String("UAUAnQEqnwBfAABHCIWFiIWEiAICAAYoDwh1VJruIdVSa7iHVUmu4h1VJruIdVSa7iG8AP7+pTYA")).Check();
        new WhepVpxReuseCheck(VideoStreamCodec.Vp9,
            Convert.FromBase64String("gkmDQgAJ8AX2ADgkHBhCAAAwYAAAZz///uFgP////8VAf////9i2DqKmUUueAA=="),
            Convert.FromBase64String("gkmDQgAJ8AX2ADgkHBhCAAAwYAAAZz///uE2P////+Gv3///+8E6iplFLng="),
            Convert.FromBase64String("gkmDQgAD8AL2ADgkHBhCAAAwYAAAQQA="),
            Convert.FromBase64String("gkmDQgAJ4AXmADgkHBhCAAAwYAAAZz///uFgE7uM+GT4AA==")).Check();
    }

    private object Playback()
    {
        var playback = Activator.CreateInstance(Sink, [48000, 2, this])!;
        Sink.GetProperty("AllowVideoOnly", Hidden)!.SetValue(playback, true);
        return playback;
    }

    private static TimeSpan Pts(int index) => TimeSpan.FromMilliseconds(90 + 40 * index);
    private static VideoDecoderOutput Queue(object playback) =>
        Sink.GetMethod("QueueVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);

    private void Check()
    {
        var playback = Playback();
        Sink.GetProperty("Observer", Hidden)!.SetValue(playback, this);
        using var stop = new CancellationTokenSource();
        // Signal BT.709 full range on VP9 to exercise color conversion in reused storage.
        if (codec == VideoStreamCodec.Vp9) first[4] = 0x50;
        var source = VideoCancellationCheck.DecodeWhep(playback, registry, stop, codec,
            Enumerable.Repeat(first, 96).ToArray());
        if (codec == VideoStreamCodec.Vp9) first[4] = 0;
        if (observed.Count != 96 || allocated > 64 * 512)
            throw new IOException($"WHEP {codec}: {observed.Count} pictures, {allocated} managed bytes for 64 frames after warmup.");

        now = TimeSpan.FromMilliseconds(300).Ticks;
        var retained = source.GetVideo();
        // Keep feeding the same queue after the WHEP input ends. Evict a full queue at each size
        // and advance the shown frame so that incorrectly recycled GetVideo results are overwritten.
        using var decoder = registry.CreateDecoder(codec, Queue(playback));
        int index = 96;
        ScreenFrame? Next(byte[] key)
        {
            for (int i = 0; i < 32; i++) decoder.Push(key, Pts(index++));
            return source.GetVideo();
        }
        var changed = Next(second);
        _ = Next(second); // Reuse released 160x96 buffers before resizing clears the spare stack.
        var resized = Next(small);
        var restored = Next(first);
        if (!observed.SequenceEqual(Enumerable.Range(0, index).Select(Pts)))
            throw new IOException($"Incorrect WHEP {codec} observer timestamps.");
        Sink.GetMethod("Clear")!.Invoke(playback, null);
        if (codec == VideoStreamCodec.Vp9) CheckPixels(retained, 85, 150, 182);
        else CheckPixels(retained, 64, 160, 192);
        CheckPixels(changed, 192, 80, 112);
        CheckPixels(resized, 128, 128, 128, 64, 48);
        CheckPixels(restored, 64, 160, 192);
        CheckCallbacks();
        Console.WriteLine($"PASS: WHEP {codec} allocated {allocated} managed bytes for 64 decoded frames after warmup. " +
            "Checked PTS, retained frames, resizing and independent callbacks.");
        CheckRtmp();
        CheckRtmpCallbacks();
    }

    public void OnVideoFrame(TimeSpan time)
    {
        observed.Add(time);
        stopOnPicture?.Cancel();
        // Measure between synchronous decoder callbacks after filling the playback queue.
        if (observed.Count == 32) before = GC.GetAllocatedBytesForCurrentThread();
        if (observed.Count == 96) allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    }

    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }

    private void CheckCallbacks()
    {
        foreach (string route in new[] { "direct", "wrapper", "multicast" })
        {
            var queue = Queue(Playback());
            var pictures = new List<ScreenFrame>();
            VideoDecoderOutput keep = (frame, pts, duration) =>
            {
                if (pts != Pts(pictures.Count) || duration != (pictures.Count == 0
                    ? TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30) : TimeSpan.FromMilliseconds(40)))
                    throw new IOException($"Incorrect {codec} {route} picture timing.");
                pictures.Add(frame);
            };
            VideoDecoderOutput callback = route switch
            {
                "wrapper" => (frame, pts, duration) => { keep(frame, pts, duration); queue(frame, pts, duration); },
                "multicast" => keep + queue,
                _ => keep
            };
            using var decoder = registry.CreateDecoder(codec, callback);
            for (int i = 0; i < 32; i++) decoder.Push(i == 0 ? first : second, Pts(i));
            if (pictures.Count != 32 || pictures.Select(p => p.Pixels).Distinct().Count() != 32)
                throw new IOException($"Reused a {codec} {route} callback picture.");
            CheckPixels(pictures[0], 64, 160, 192);
            try { decoder.Push(odd, Pts(32)); throw new IOException($"Accepted odd {codec} outside RTMP."); }
            catch (NotSupportedException) { }
        }
    }

    private void CheckRtmp()
    {
        observed.Clear();
        var playback = Playback();
        Sink.GetProperty("Observer", Hidden)!.SetValue(playback, this);
        using var receiver = VideoCancellationCheck.CreateRtmp(playback, registry, hlg: false);
        var decode = receiver.GetType().GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
        var read = Sink.GetMethod("ReadVideo")!.CreateDelegate<Func<ScreenFrame?>>(playback);
        byte[] id = codec == VideoStreamCodec.Vp8 ? "vp08"u8.ToArray() : "vp09"u8.ToArray();
        int index = 0;
        void Header(byte flags, byte matrix) => decode(9, 0, [0x90, .. id, 0, 0, flags, 2, 2, matrix, 0, 0]);
        ScreenFrame? Next(byte[] key, int count = 32)
        {
            byte[] tag = [0x91, .. id, .. key];
            for (int i = 0; i < count; i++) decode(9, (uint)Pts(index++).TotalMilliseconds, tag);
            now += TimeSpan.FromMilliseconds(300).Ticks;
            return read();
        }

        // VP8 uses vpcC, VP9 must ignore it and use the picture's BT.709 full-range flags.
        Header(0x83, (byte)(codec == VideoStreamCodec.Vp8 ? 1 : 6));
        if (codec == VideoStreamCodec.Vp9) first[4] = 0x50;
        var retained = Next(first, 96);
        if (codec == VideoStreamCodec.Vp9) first[4] = 0;
        if (observed.Count != 96 || allocated > 64 * 512)
            throw new IOException($"RTMP {codec}: {observed.Count} pictures, {allocated} managed bytes for 64 frames after warmup.");
        if (codec == VideoStreamCodec.Vp8)
        {
            Header(0x82, 1);
            CheckPixels(Next(first), 79, 153, 189);
            Header(0x83, 6);
            CheckPixels(Next(first), 71, 157, 185);
            Header(0x82, 6);
        }
        var changed = Next(second);
        var padded = Next(odd);
        var resized = Next(small);
        var restored = Next(first);
        if (!observed.SequenceEqual(Enumerable.Range(0, index).Select(Pts)))
            throw new IOException($"Incorrect RTMP {codec} observer timestamps.");
        Sink.GetMethod("Clear")!.Invoke(playback, null);
        CheckPixels(retained, 85, 150, 182);
        CheckPixels(changed, 192, 80, 112);
        CheckPixels(padded, 64, 128, 128);
        CheckPixels(resized, 128, 128, 128, 64, 48);
        CheckPixels(restored, 64, 160, 192);
        // The direct owned path must honor cancellation inside the observer before enqueuing.
        using var stop = new CancellationTokenSource();
        receiver.GetType().GetProperty("Cancellation", Hidden)!.SetValue(receiver, stop.Token);
        stopOnPicture = stop;
        try { Next(first, 1); throw new IOException($"RTMP {codec} ignored cancellation."); }
        catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
        finally { stopOnPicture = null; }
        var queue = Sink.GetField("video", Hidden)!.GetValue(playback)!;
        if (observed.Count != index || (int)queue.GetType().GetProperty("Count")!.GetValue(queue)! != 0)
            throw new IOException($"RTMP {codec} queued a cancelled picture.");
        Console.WriteLine($"PASS: RTMP {codec} allocated {allocated} managed bytes for 64 decoded frames after warmup. " +
            "Checked colors, PTS, retained frames, resizing and padding.");
    }

    private void CheckRtmpCallbacks()
    {
        foreach (bool multicast in new[] { false, true })
        {
            var handler = new WrappedVpx(codec, multicast);
            var registered = new VideoCodecRegistry();
            registered.Register(handler);
            var playback = Playback();
            using var receiver = VideoCancellationCheck.CreateRtmp(playback, registered, hlg: false);
            var decode = receiver.GetType().GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
            ReadOnlySpan<byte> id = codec == VideoStreamCodec.Vp8 ? "vp08"u8 : "vp09"u8;
            decode(9, 0, [0x90, .. id, 0, 0, 0x83, 2, 2, 1, 0, 0]);
            for (uint i = 0; i < 32; i++) decode(9, i * 40, [0x91, .. id, .. first]);
            if (handler.Pictures.Count != 32 || handler.Pictures.Select(p => p.Pixels).Distinct().Count() != 32 ||
                ((HashSet<ScreenFrame>)Sink.GetField("owned", Hidden)!.GetValue(playback)!).Count != 0)
                throw new IOException($"RTMP {codec} bypassed or recycled a registered callback picture.");
            CheckPixels(handler.Pictures[0], 64, 160, 192);
            now += TimeSpan.FromMilliseconds(300).Ticks;
            var frame = (ScreenFrame?)Sink.GetMethod("ReadVideo")!.Invoke(playback, null);
            if (codec == VideoStreamCodec.Vp8) CheckPixels(frame, 85, 150, 182);
            else CheckPixels(frame, 64, 160, 192);
        }
    }

    // A registered factory can return the built-in decoder while retaining every raw picture.
    private sealed class WrappedVpx(VideoStreamCodec codec, bool multicast) : IVideoDecoderFactory
    {
        public string Identifier => "wrapped-vpx";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [codec];
        public bool IsAvailable(VideoStreamCodec codec) => true;
        internal readonly List<ScreenFrame> Pictures = [];
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
        {
            VideoDecoderOutput keep = (frame, _, _) => Pictures.Add(frame);
            VideoDecoderOutput send = multicast ? keep + output :
                (frame, pts, duration) => { keep(frame, pts, duration); output(frame, pts, duration); };
            return new VideoCodecRegistry().CreateDecoder(codec, send);
        }
    }

    private void CheckPixels(ScreenFrame? frame, byte y, byte u, byte v, int width = 160, int height = 96)
    {
        int luma = width * height;
        if (frame == null || frame.Width != width || frame.Height != height || frame.Pixels.Length != luma * 3 / 2 ||
            frame.Pixels.Span[..luma].ContainsAnyExcept(y))
            throw new IOException($"Incorrect {codec} dimensions or luma, expected {width}x{height} Y={y}.");
        var pixels = frame.Pixels.Span;
        for (int i = luma; i < pixels.Length; i += 2)
            if (pixels[i] != u || pixels[i + 1] != v) throw new IOException($"Incorrect {codec} chroma at {i}.");
    }
}
