using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

// Leave the decoder's last picture queued. A sequence change must preserve it,
// but the end of the publisher discards the whole presentation queue.
internal sealed class PreviewDisconnect : IVideoDecoderFactory
{
    public string Identifier => "preview-disconnect";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.H264AnnexB;
    private int drains, copies;

    public static async Task CheckAsync(CancellationToken token)
    {
        var probe = new PreviewDisconnect();
        var codecs = new VideoCodecRegistry();
        codecs.Register(probe);
        await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0, videoCodecs: codecs);
        await receiver.ConnectAsync(token);
        foreach (var end in new[] { "close", "EOF", "sequence" })
        {
            int drains = probe.drains, copies = probe.copies;
            using (var sender = new RtmpPublisher($"rtmp://127.0.0.1:{receiver.LocalEndpoint!.Port}/live/preview"))
            {
                await sender.ConnectAsync(token);
                while (receiver.PlaybackState != StreamPlaybackState.Connected) await Task.Delay(5, token);
                await sender.SendMediaAsync(9, 0, new byte[] { 0x17, 0, 0, 0, 0,
                    1, 66, 0, 30, 0xff, 0xe1, 0, 5, 0x67, 66, 0, 30, 1, 1, 0, 2, 0x68, 1 }, token);
                await sender.SendMediaAsync(9, 0, new byte[] { 0x17, 1, 0, 0, 0, 0, 0, 0, 1, 0x65 }, token);
                if (end == "sequence") await sender.SendMediaAsync(9, 0, new byte[] { 0x17, 2, 0, 0, 0 }, token);
                if (end != "EOF") await sender.CloseStreamAsync(token);
            }
            while (receiver.PlaybackState != StreamPlaybackState.Listening) await Task.Delay(5, token);
            if (probe.drains != drains + 1 || probe.copies - copies != (end == "sequence" ? 1 : 0))
                throw new IOException($"Preview {end}: {probe.drains - drains} drains, {probe.copies - copies} readbacks.");
        }
        Console.WriteLine("PASS: preview drains preserve sequence boundaries and avoid readback on close and EOF");
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open =
            (emit, _) => (new Decoder(this, emit), 2);
        return (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [output, open, 1024, true])!;
    }

    private sealed class Decoder(PreviewDisconnect owner, GpuVideoDecoderOutput emit) : IVideoDecoder
    {
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            using var frame = new Picture(owner);
            emit(frame, pts, TimeSpan.FromMilliseconds(33));
        }
        public void Drain() => Interlocked.Increment(ref owner.drains);
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class Picture(PreviewDisconnect owner)
        : GpuVideoFrame(2, 2, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.IOSurface)
    {
        public override GpuVideoFrame Retain() => new Picture(owner);
        public override bool TryCopyTo(Span<byte> pixels)
        {
            Interlocked.Increment(ref owner.copies);
            pixels.Clear();
            return true;
        }
        public override void Dispose() { }
    }
}
