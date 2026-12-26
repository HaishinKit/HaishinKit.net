using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

internal sealed class PlaybackPictureReuseCheck : TimeProvider, IStreamPlaybackObserver
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type Sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
    private readonly List<TimeSpan> observed = new(160);
    private long now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => now;
    public void OnVideoFrame(TimeSpan time) => observed.Add(time);
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }

    private static TimeSpan Pts(int index) => TimeSpan.FromTicks(123 + index * 400_000L);

    internal static void Run(string name, Func<VideoDecoderOutput, IVideoDecoder> create,
        byte[] key, byte[]? resized = null, bool hlg = false)
    {
        var clock = new PlaybackPictureReuseCheck();
        var playback = Activator.CreateInstance(Sink, [48000, 2, clock])!;
        Sink.GetProperty("AllowVideoOnly", Hidden)!.SetValue(playback, true);
        Sink.GetProperty("Observer", Hidden)!.SetValue(playback, clock);
        var queue = Sink.GetMethod(hlg ? "QueueHlgVideo" : "QueueVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);
        var read = Sink.GetMethod("ReadVideo")!.CreateDelegate<Func<ScreenFrame?>>(playback);
        var rent = Sink.GetMethod("RentPicture", Hidden)!.CreateDelegate<Func<int, byte[]>>(playback);

        using var decoder = create(queue);
        int index = 0;
        void Push(byte[] packet, int count)
        {
            for (int i = 0; i < count; i++) decoder.Push(packet, Pts(index++));
        }
        Push(key, 32); // Fill the queue and begin evicting unread pictures.
        long before = GC.GetAllocatedBytesForCurrentThread();
        Push(key, 64);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        decoder.Drain();
        clock.now = TimeSpan.FromMilliseconds(300).Ticks;
        var retained = read() ?? throw new IOException($"{name}: missing picture.");
        decoder.Reset();
        Push(key, 32);
        if (read() is not { } next || retained.Pixels.Equals(next.Pixels) || allocated > 64 * 512)
            throw new IOException($"{name}: invalid reuse, allocated {allocated} bytes for 64 pictures.");
        // Advance the displayed picture and overwrite every spare buffer.
        for (int i = 0; i < 24; i++) Array.Fill(rent(retained.Pixels.Length), (byte)255);
        if (resized != null) Push(resized, 32);
        decoder.Drain();
        if (!clock.observed.SequenceEqual(Enumerable.Range(0, index).Select(Pts)))
            throw new IOException($"{name}: incorrect observer timestamps after drain/reset.");
        var last = read() ?? throw new IOException($"{name}: missing last picture.");

        // Model a decoder still emitting synchronous output after cancellation.
        var cancellation = Sink.GetProperty("VideoCancellation", Hidden)!;
        cancellation.SetValue(playback, new CancellationToken(canceled: true));
        decoder.Reset();
        decoder.Push(key, Pts(index));
        decoder.Drain();
        cancellation.SetValue(playback, CancellationToken.None);
        if (clock.observed.Count != index) throw new IOException($"{name}: delivered cancelled picture.");

        // The last target of a multicast delegate can be the playback queue. The
        // other target must still receive an independent picture for every push.
        foreach (string route in new[] { "direct", "wrapper", "multicast" })
        {
            var frames = new List<ScreenFrame>();
            VideoDecoderOutput keep = (frame, _, _) => frames.Add(frame);
            using var custom = create(route switch
            {
                "wrapper" => (frame, pts, duration) => { frames.Add(frame); queue(frame, pts, duration); },
                "multicast" => keep + queue,
                _ => keep
            });
            for (int i = 0; i < 32; i++) custom.Push(key, Pts(index++));
            custom.Push(resized ?? key, Pts(index++));
            custom.Drain();
            if (frames.Count != 33 || frames.Select(f => f.Pixels).Distinct().Count() != frames.Count ||
                !retained.Pixels.Span.SequenceEqual(frames[0].Pixels.Span) ||
                !last.Pixels.Span.SequenceEqual(frames[^1].Pixels.Span))
                throw new IOException($"{name} {route}: modified retained picture or shared callback storage.");
        }
        Console.WriteLine($"PASS {name} {(hlg ? "HLG P010" : "SDR NV12")} playback allocated {allocated} managed bytes for 64 pictures after warmup. " +
            "Checked timestamps, cancellation, retained pictures and independent callbacks.");
    }
}
