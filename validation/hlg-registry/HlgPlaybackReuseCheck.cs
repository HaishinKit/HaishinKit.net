using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

internal sealed class HlgPlaybackReuseCheck : TimeProvider, IStreamPlaybackObserver
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    readonly List<TimeSpan> observed = new(128);
    long now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => now;
    public void OnVideoFrame(TimeSpan pts) => observed.Add(pts);
    public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int rate, int channels) { }

    // Main10 HLG keyframes. The HEVC fixture also appears in validation/linux-hevc-hlg.
    internal static byte[] Keyframe(bool av1) => Convert.FromBase64String(av1
        ? "EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4="
        : "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
          "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");

    internal static void Run(IVideoDecoderFactory factory, bool av1)
    {
        var clock = new HlgPlaybackReuseCheck();
        var sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(sink, [48000, 2, clock])!;
        sink.GetProperty("AllowVideoOnly", Hidden)!.SetValue(playback, true);
        sink.GetProperty("Observer", Hidden)!.SetValue(playback, clock);
        var read = sink.GetMethod("ReadVideo")!.CreateDelegate<Func<ScreenFrame?>>(playback);
        var rent = sink.GetMethod("RentPicture", Hidden)!.CreateDelegate<Func<int, byte[]>>(playback);
        var codecs = new VideoCodecRegistry { HlgDecoder = factory };
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
        using var receiver = (IDisposable)Activator.CreateInstance(type, [playback, null, codecs, true, false])!;
        var decode = type.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
        var key = Keyframe(av1);
        byte[] header, tag;
        if (av1)
        {
            header = [0x90, .. "av01"u8, 0x81, 0, 0x4c, 0];
            tag = [0x91, .. "av01"u8, .. key];
        }
        else
        {
            var packetizer = type.Assembly.GetType("HaishinKit.Streaming.Rtmp.HevcRtmpPacketizer", true)!;
            var writer = Activator.CreateInstance(packetizer, [ReadOnlyMemory<byte>.Empty])!;
            using var frame = new MemoryStream();
            header = (byte[])packetizer.GetMethod("WriteFrame")!.Invoke(writer, [(ReadOnlyMemory<byte>)key, 0, frame])!;
            tag = frame.ToArray();
        }
        decode(9, 0, header);
        int index = 0;
        void Push(int count)
        {
            for (int i = 0; i < count; i++) decode(9, (uint)(2000 + 40 * index++), tag);
        }
        Push(32);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Push(64);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        clock.now = TimeSpan.FromMilliseconds(300).Ticks;
        var retained = read() ?? throw new IOException("Missing HLG playback picture.");
        byte[] expected = retained.Pixels.ToArray();
        Push(32);
        type.GetMethod("Drain", Hidden)!.Invoke(receiver, [CancellationToken.None]);
        if (allocated > 64 * 512 || retained.Format != VideoLayerFormat.P010HlgBt2020 ||
            retained.Width != (av1 ? 160 : 96) || retained.Height != (av1 ? 96 : 64) ||
            read() is not { } next || retained.Pixels.Equals(next.Pixels) ||
            !clock.observed.SequenceEqual(Enumerable.Range(0, index).Select(i => TimeSpan.FromMilliseconds(2000 + 40 * i))))
            throw new IOException($"{factory.Identifier} HLG reuse or timeline failed, allocated {allocated} bytes.");
        for (int i = 0; i < 24; i++) Array.Fill(rent(expected.Length), (byte)255);
        if (!retained.Pixels.Span.SequenceEqual(expected)) throw new IOException("Recycled public HLG picture.");
        Console.WriteLine($"PASS {factory.Identifier} Enhanced RTMP HLG allocated {allocated} bytes for 64 pictures after warmup.");
    }
}
