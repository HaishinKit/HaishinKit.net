using HaishinKit.Codecs;
using HaishinKit.Codecs.VideoToolbox;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static class Av1GpuPlayback
{
    sealed class Decisions : IProgress<VideoCodecSelection>
    {
        internal readonly List<VideoCodecSelection> Items = [];
        public void Report(VideoCodecSelection selection) => Items.Add(selection);
    }

    // 160x96 Main key frames produced by validation/macos-video and validation/hlg-output.
    internal static readonly byte[] Sdr = Convert.FromBase64String("EgAKCgAAAAO0/fNr5AEyHxAAgCAAAIAAILRKKCMC+KFUnUX8tz0MGlmSJlZ4JWA=");
    internal static readonly byte[] Hlg = Convert.FromBase64String("EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4=");

    internal static void Run(bool refuseSession = false)
    {
        const VideoStreamCodec codec = VideoStreamCodec.Av1;
        bool apple = OperatingSystem.IsMacOS();
        string backend = apple ? "video-toolbox" : "vaapi";
        var storage = apple ? VideoSurfaceStorage.IOSurface : VideoSurfaceStorage.DmaBuf;
        bool supported = !apple || VideoToolboxAv1Decoder.IsHardwareSupported;
        bool available = supported && (!apple || AppleVideoFrame.IsSupported);
        bool hardware = supported && !refuseSession;
        bool native = available && !refuseSession;
        var factory = new GpuPlaybackDecoderFactory(codec);
        bool registered = factory.IsAvailable(codec);
        if (!apple && !registered)
            throw new NotSupportedException("This check requires a VA-API AV1 decoder and DMA-BUF export.");
        if (registered != available || factory.IsAvailable(VideoStreamCodec.HevcAnnexB))
            throw new IOException("Unexpected AV1 GPU registration.");
        var automatic = new VideoCodecRegistry();
        automatic.Register(factory);
        CheckPlayback(output => automatic.CreateDecoder(codec, output), hlg: false, native);
        var decisions = new Decisions();
        var defaults = new VideoCodecRegistry
        {
            Av1MaximumRetainedBytes = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes,
            DecoderSelectionProgress = decisions
        };
        CheckPlayback(output => defaults.CreateDecoder(codec, output), hlg: false, native);
        if (apple && (decisions.Items is not [{ Codec: codec, Hlg: false } choice] ||
            choice.Backend != (hardware ? backend : null) ||
            (hardware ? choice.Failures.Count != 0 : choice.Failures is not [{ Backend: "video-toolbox" }])))
            throw new IOException("Incorrect AV1 hardware or libaom decision.");
        foreach (bool hlg in new[] { false, true })
        {
            var registry = hlg
                ? CodecCapabilities.CreateHlgDecoderRegistry(backend, codec, preferGpuFrames: true)
                : CodecCapabilities.CreateHardwareDecoderRegistry(backend, codec,
                    GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes);
            IVideoDecoder Create(VideoDecoderOutput output) => hlg
                ? registry.HlgDecoder!.Create(codec, output) : registry.CreateDecoder(codec, output);
            var packet = hlg ? Hlg : Sdr;
            if (!native)
            {
                Reject(() => VideoCodec.CreateGpuDecoder(codec, (_, _, _) => { }, hlg), packet);
                if (!VideoToolboxAv1Decoder.IsHardwareSupported || refuseSession)
                    Reject(() => Create((_, _, _) => { }), packet);
                continue;
            }
            int count = 0;
            using var direct = VideoCodec.CreateGpuDecoder(codec, (frame, pts, duration) =>
            {
                if (frame.Storage != storage || frame.Width != 160 || frame.Height != 96 ||
                    frame.Format != (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601) ||
                    pts.Ticks != 123 || duration <= TimeSpan.Zero)
                    throw new IOException("Invalid AV1 direct surface.");
                count++;
            }, hlg);
            direct.Push(packet, TimeSpan.FromTicks(123));
            direct.Drain();
            if (count != 1) throw new IOException("Expected one direct AV1 surface.");
            CheckPlayback(Create, hlg, native);
        }
        Console.WriteLine(native ? $"PASS AV1 {storage} playback and direct SDR/HLG output."
            : "PASS AV1 automatic host playback and explicit GPU rejection.");

        static void Reject(Func<IVideoDecoder> open, byte[] packet)
        {
            try
            {
                using var decoder = open();
                decoder.Push(packet, TimeSpan.FromTicks(123));
                decoder.Drain();
                throw new IOException("GPU-only AV1 selection silently fell back to software.");
            }
            catch (NotSupportedException) { }
        }
    }

    static void CheckPlayback(Func<VideoDecoderOutput, IVideoDecoder> open, bool hlg, bool native)
    {
        int count = 0;
        VideoLayer layer = default;
        using var player = open((picture, pts, duration) =>
        {
            if (picture.Width != 160 || picture.Height != 96 || duration <= TimeSpan.Zero || pts.Ticks != 123 ||
                picture.Format != (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601))
                throw new IOException("Invalid AV1 playback picture.");
            layer = new(picture.Pixels, 160, 96, 0, 0, 160, 96) { Format = picture.Format };
            count++;
        });
        player.Push(hlg ? Hlg : Sdr, TimeSpan.FromTicks(123));
        player.Drain();
        using var retained = GpuPlaybackDecoderFactory.Retain(layer);
        if (count != 1 || (retained != null) != native ||
            retained != null && retained.Storage != (OperatingSystem.IsMacOS() ? VideoSurfaceStorage.IOSurface : VideoSurfaceStorage.DmaBuf))
            throw new IOException("Unexpected AV1 playback backend or picture count.");
        player.Reset();
        if (retained != null)
        {
            var pixels = new byte[retained.ByteCount];
            if (!retained.TryCopyTo(pixels) || !pixels.AsSpan().SequenceEqual(layer.Pixels.Span))
                throw new IOException("AV1 pixels changed after reset.");
        }
    }
}
