using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;

internal sealed class WhepVideoReuseCheck(bool owned) : IVideoDecoderFactory, IVideoDecoder, IStreamPlaybackObserver
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type Sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
    private readonly object playback = Activator.CreateInstance(Sink, [48000, 2, new Clock()])!;
    private readonly List<TimeSpan> observed = [];
    private readonly List<ScreenFrame> pictures = [];
    private Func<int, byte[]> rent = null!;
    private VideoDecoderOutput output = null!;

    internal static void Run()
    {
        new WhepVideoReuseCheck(owned: true).Check();
        new WhepVideoReuseCheck(owned: false).Check();
        Console.WriteLine("PASS: WHEP AVC picture reuse, retained frames, RTCP alignment and original observer PTS.");
    }

    private void Check()
    {
        rent = Sink.GetMethod("RentPicture", Hidden)!.CreateDelegate<Func<int, byte[]>>(playback);
        Sink.GetProperty("Observer", Hidden)!.SetValue(playback, this);
        var registry = new VideoCodecRegistry();
        registry.Register(this);
        using var stop = new CancellationTokenSource();
        var source = VideoCancellationCheck.DecodeWhep(playback, registry, stop, VideoStreamCodec.H264AnnexB,
            Enumerable.Repeat(WhepAvcRecoveryCheck.First, 14).ToArray());
        if (!observed.SequenceEqual(Enumerable.Range(0, 14).Select(i => TimeSpan.FromMilliseconds(90 + 40 * i))))
            throw new IOException("WHEP alignment changed observer PTS.");

        var reader = new PlaybackVideoReader();
        var cursor = new StreamPlaybackCursor();
        cursor.Select(source);
        cursor.Drain(); // Checking identity must not withdraw the first picture from reuse.
        var first = reader.Read(source)!;
        if (first.Pixels.Span[0] != 2 || cursor.ReadAudio()?.Samples.Span[0] != 4)
            throw new IOException("WHEP did not clear the old timeline or align video 80 ms ahead.");
        cursor.ReadAudio();
        var second = reader.Read(source)!;
        if (second.Pixels.Span[0] != 3 || first.Pixels.Equals(second.Pixels) != owned ||
            pictures[2].Pixels.Equals((ReadOnlyMemory<byte>)rent(6)) != owned)
            throw new IOException("WHEP did not respect decoder or reader ownership.");
        var retained = source.GetVideo()!;
        if (!ReferenceEquals(retained, pictures[3]) || !owned && !ReferenceEquals(second, retained))
            throw new IOException("WHEP replaced a borrowed picture.");
        cursor.Drain();
        cursor.Drain();
        Array.Fill(rent(6), (byte)255);
        Sink.GetMethod("Clear")!.Invoke(playback, null);
        if (reader.Read(source) != null || retained.Pixels.Span[0] != 3)
            throw new IOException("WHEP invalidated a retained picture or kept a stale preview.");
    }

    public string Identifier => "whep-reuse";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.H264AnnexB;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput callback)
    {
        output = owned ? VideoCancellationCheck.OwnedOutput(callback) : callback;
        return this;
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
    {
        int i = pictures.Count;
        // Simulate the first valid RTCP report after two decoded pictures.
        if (i == 2)
        {
            Sink.GetMethod("ResynchronizeVideo", Hidden)!.Invoke(playback, [TimeSpan.FromMilliseconds(80)]);
            // An existing pool of the same size does not grant ownership of custom output.
            if (!owned) _ = rent(6);
        }
        Sink.GetMethod("AddAudio")!.Invoke(playback, [pts, Enumerable.Repeat((short)i, 3840).ToArray()]);
        var pixels = owned ? rent(6) : new byte[6];
        pixels[0] = (byte)i;
        pictures.Add(new ScreenFrame(pixels, 2, 2));
        output(pictures[i], pts, TimeSpan.FromMilliseconds(40));
    }

    public void OnVideoFrame(TimeSpan time) => observed.Add(time);
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }
    public void Reset() { }
    public void Drain() { }
    public void Dispose() { }

    private sealed class Clock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }
}
