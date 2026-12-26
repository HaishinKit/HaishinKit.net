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
        void Push(byte[] payload, uint timestamp = 0) => decoderType.GetMethod("Push")!.Invoke(decoder,
            [Activator.CreateInstance(messageType, [(byte)9, 1u, timestamp, payload])!]);

        Push([0x90, .. "vp08"u8, 0, 0, 0x82, 2, 2, 6, 0, 0]); // Limited BT.601.
        Push([0x93, .. "vp08"u8, 1]); // A keyframe, retained by the registered decoder.
        Push([0x90, .. "vp08"u8, 0, 0, 0x83, 2, 2, 1, 0, 0]); // Full-range BT.709.

        object queue = playbackType.GetField("video", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(playback)!;
        var first = queue.GetType().GetProperty("First")!;
        ScreenFrame ReadFrame()
        {
            var entry = first.GetValue(queue)
                ?? throw new InvalidDataException("The decoder did not drain its delayed frame.");
            var frame = (ScreenFrame)entry.GetType().GetProperty("Value")!.GetValue(entry)!;
            queue.GetType().GetMethod("RemoveFirst")!.Invoke(queue, null);
            return frame;
        }
        if (first.GetValue(queue) != null)
            throw new InvalidDataException("The sequence header drained the old decoder before the first picture.");
        Push([0x93, .. "vp08"u8, 1], 40);
        if (!ReadFrame().Pixels.Span.SequenceEqual(new byte[] { 80, 80, 80, 80, 100, 150 }))
            throw new InvalidDataException("A delayed frame was converted using the next configuration's color metadata.");
        Push([0x92, .. "vp08"u8]);
        if (!ReadFrame().Pixels.Span.SequenceEqual(new byte[] { 86, 86, 86, 86, 102, 149 }))
            throw new InvalidDataException("The replacement decoder did not apply full-range BT.709 conversion.");
        Console.WriteLine("PASS VP8 delayed frames use their own sequence's color configuration");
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
        private TimeSpan? pending;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? decodeTime = null) => pending = pts;
        public void Drain()
        {
            if (pending is not { } pts) return;
            pending = null;
            output(new ScreenFrame(new byte[] { 80, 80, 80, 80, 100, 150 }, 2, 2), pts, TimeSpan.FromTicks(333333));
        }
        public void Reset() => pending = null;
        public void Dispose() { }
    }
}
