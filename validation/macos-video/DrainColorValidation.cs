using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

// Exercise a configuration change with a decoder that returns its last frame from Drain.
internal static class DrainColorValidation
{
    public static void Run()
    {
        var playbackType = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
        object playback = Activator.CreateInstance(playbackType, [48000, 2, TimeProvider.System])!;
        var registry = new VideoCodecRegistry();
        registry.Register(new DelayedFactory());
        var rtmp = typeof(RtmpInput).Assembly;
        var decoderType = rtmp.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder")!;
        using var decoder = (IDisposable)Activator.CreateInstance(decoderType, [playback, null, registry, false, false])!;
        var messageType = rtmp.GetType("HaishinKit.Streaming.Rtmp.RtmpChunks+Message")!;
        void Push(byte[] payload) => decoderType.GetMethod("Push")!.Invoke(decoder,
            [Activator.CreateInstance(messageType, [(byte)9, 1u, 0u, payload])!]);

        Push([0x90, .. "vp08"u8, 0, 0, 0x82, 2, 2, 6, 0, 0]); // Limited BT.601.
        Push([0x93, .. "vp08"u8, 1]); // A keyframe, retained by the registered decoder.
        Push([0x90, .. "vp08"u8, 0, 0, 0x83, 2, 2, 1, 0, 0]); // Full-range BT.709.

        object queue = playbackType.GetField("video", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(playback)!;
        object first = queue.GetType().GetProperty("First")!.GetValue(queue)
            ?? throw new InvalidDataException("The old decoder did not drain its delayed frame.");
        var frame = (ScreenFrame)first.GetType().GetProperty("Value")!.GetValue(first)!;
        if (!frame.Pixels.Span.SequenceEqual(new byte[] { 80, 80, 80, 80, 100, 150 }))
            throw new InvalidDataException("A delayed frame was converted using the next configuration's color metadata.");
        Console.WriteLine("PASS VP8 delayed frame retains old color configuration during SequenceStart change");
    }

    private sealed class DelayedFactory : IVideoDecoderFactory
    {
        public string Identifier => "delayed-color-validation";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Vp8];
        public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Vp8;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new DelayedDecoder(output);
    }

    private sealed class DelayedDecoder(VideoDecoderOutput output) : IVideoDecoder
    {
        private bool pending;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? decodeTime = null) => pending = true;
        public void Drain()
        {
            if (!pending) return;
            pending = false;
            output(new ScreenFrame(new byte[] { 80, 80, 80, 80, 100, 150 }, 2, 2), TimeSpan.Zero, TimeSpan.FromTicks(333333));
        }
        public void Reset() => pending = false;
        public void Dispose() { }
    }
}
