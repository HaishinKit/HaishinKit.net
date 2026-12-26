using HaishinKit.Codecs;
using HaishinKit.Streaming;

// Capture exactly what the WHEP decode loop sends to a registered decoder.
internal sealed class WhepAvcRecoveryCheck : IVideoDecoderFactory, IVideoDecoder
{
    private static readonly byte[] Aud = [0, 0, 0, 1, 9, 0xf0];
    private static readonly byte[] Sps = [0, 0, 1, 0x67, 0x42, 0, 30, 0x80];
    private static readonly byte[] Pps = [0, 0, 0, 1, 0x68, 0xc0];
    private static readonly byte[] Key = [0, 0, 1, 0x65, 0x88];
    private static readonly byte[] Delta = [0, 0, 1, 0x41, 0x88];
    internal static readonly byte[] First = [.. Sps, .. Pps, .. Key];
    private readonly List<(byte[] Data, TimeSpan Pts, TimeSpan? Dts)> pushes = [];

    internal static void Run()
    {
        AudioCodecRegistry.Shared.Register(new VideoCancellationCheck.UnusedOpus());
        // An unconfigured IDR, or sets found only after its first slice, cannot start playback.
        Check(First, Key, [.. Key, .. Sps, .. Pps], Key, [.. Pps, .. Key], First);
        Check(First, [.. Sps, .. Key], Key, [.. Pps, .. Key]);
        foreach (byte[] included in new byte[][] { [], Sps, Pps, [.. Sps, .. Pps] })
            Check([.. Aud, .. First], Sps, Pps, Delta, [.. Aud, .. included, .. Key]);

        byte[] padded = [0, 0, .. Aud, .. Sps, 0, 0, .. Pps, 0, 0, .. Key, 0, 0, .. Key, 0];
        Check(padded, padded);
        Check(First, Sps, Pps, [0, 0, 1, 0x65], [0, 0, 0, 1, 0x65, 0, 0],
            [0, 0, 1, 0x65, 0, .. Aud], [0, 0, 1, 0xe5, 0x88], [.. Delta, .. Key],
            [.. Key, 0, 0, 1, 0x65], [0x41, 0x80, .. Key], [0, 0, 1, .. Delta, .. Key], Delta, Key);
        // Empty NAL units and parameter sets after a slice can break native decoders.
        // Wait for an intact picture, keeping only the sets preceding the first slice.
        Check(First, Sps, Pps, [0, 0, 1, .. Key], [.. Key, 0, 0, 0, 1, .. Key],
            [.. Key, 0, 0, 1], [.. Key, 0, 0, 0, 1, 0, 0], Delta, Key);
        Check(First, Sps, Pps, [.. Key, 0, 0, 1, 0x67], [.. Key, 0, 0, 1, 0x68],
            [.. Key, .. Sps, .. Pps], Delta, Key);

        // A bad replacement clears only its own cached set. Even a valid replacement
        // in the same packet cannot make the damaged packet safe to submit.
        byte[] oversized = [.. Sps, .. new byte[65536 - Sps.Length], 2];
        foreach (byte[] bad in new byte[][] { [0, 0, 1, 0xe7, 66, 0, 30, 1], [0, 0, 1, 0x67, 66, 0, 30, 0, 0], oversized })
            Check(First, Sps, Pps, [.. bad, .. Key], Key, [.. Sps, .. Key]);
        Check(First, Sps, Pps, [0, 0, 1, 0xe8, 1, .. Key], Key, [.. Pps, .. Key]);
        Check(First, Sps, Pps, [0, 0, 1, 0x68, 0, 0, .. Pps, .. Key], Key);

        // An over-limit IDR must not anchor the clock. The exact limit exceeds the pool's retention cap.
        var large = new byte[4 * 1024 * 1024];
        First.CopyTo(large, 0);
        large[^1] = 0x80;
        Check(large, [.. large, 1], large);
        Console.WriteLine("PASS: WHEP AVC IDR recovery, split and damaged headers, AUD order, bytes and timestamps.");
    }

    private static void Check(byte[] expected, params byte[][] frames)
    {
        var test = new WhepAvcRecoveryCheck();
        var registry = new VideoCodecRegistry();
        registry.Register(test);
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(type, [48000, 2, TimeProvider.System])!;
        using var stop = new CancellationTokenSource();
        VideoCancellationCheck.DecodeWhep(playback, registry, stop, VideoStreamCodec.H264AnnexB, [.. frames, Delta]);
        var pts = TimeSpan.FromMilliseconds(90 + 40 * (frames.Length - 1));
        if (test.pushes is not [var first, var second] ||
            !first.Data.SequenceEqual(expected) || !second.Data.SequenceEqual(Delta) ||
            first.Pts != pts || second.Pts != pts + TimeSpan.FromMilliseconds(40) ||
            first.Dts != null || second.Dts != null)
            throw new IOException($"Expected WHEP {expected.Length} bytes at {pts} followed by one delta, " +
                $"received {test.pushes.Count} pushes starting at {test.pushes.FirstOrDefault().Pts}.");
    }

    public string Identifier => "whep-avc-recovery";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.H264AnnexB;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => this;
    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) => pushes.Add((data.ToArray(), pts, dts));
    public void Reset() => throw new IOException("WHEP reset its decoder during startup.");
    public void Drain() => throw new IOException("Unexpected WHEP drain.");
    public void Dispose() { }
}
